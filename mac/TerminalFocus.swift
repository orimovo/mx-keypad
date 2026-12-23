import AppKit
import ApplicationServices
import Foundation

let commands=["Copy path":"pwd | pbcopy","Ports":"lsof -nP -iTCP -sTCP:LISTEN","Status":"git status -sb",
              "Diff":"git diff","History":"git log -10 --oneline --decorate","Runs":"gh run list --limit 10",
              "Failed":"gh run list --status failure --limit 10","Checks":"gh pr checks"]
let shells:Set<String>=["zsh","bash","fish","sh","ksh","tcsh","csh","dash"]
enum Terminal:String {
    case iterm="com.googlecode.iterm2"
    case apple="com.apple.Terminal"
}
struct Job:Equatable {
    let app:String
    let pid:pid_t
    var line:String {"\(app)\t\(pid)"}
}
func provider(_ path:String)->String? {
    let name=(path as NSString).lastPathComponent
    if name=="codex" || name=="codex-aarch64-apple-darwin" || name=="codex-x86_64-apple-darwin" {return "Codex"}
    if name=="claude" {return "Claude"}
    return nil
}
func device(_ raw:String)->String? {
    guard raw.range(of:#"^(/dev/)?ttys[0-9]{1,6}\z"#,options:.regularExpression) != nil else {return nil}
    return raw.hasPrefix("/dev/") ? String(raw.dropFirst(5)):raw
}

// Read only process metadata and executable paths. Never request terminal text or command lines.
func job(_ rows:String,tty:String,executable:(pid_t)->String?)->Job? {
    var found=[Job]()
    var foreground=0
    var shell:Job?
    for row in rows.split(whereSeparator:{$0.isNewline}) {
        let f=row.split(whereSeparator:{$0.isWhitespace})
        guard f.count==4,device(String(f[0]))==tty,let pid=Int32(f[1]),pid>1,
            let group=Int32(f[2]),group>0,group==Int32(f[3]) else {continue}
        foreground+=1
        guard let path=executable(pid) else {continue}
        if pid==group && shells.contains((path as NSString).lastPathComponent) {
            shell=Job(app:"Shell",pid:pid)
        }
        guard let name=provider(path) else {continue}
        found.append(Job(app:name,pid:pid))
    }
    if foreground==1, let shell {return shell}
    return found.count==1 ? found[0]:nil
}
func foregroundJob(_ tty:String)->Job? {
    guard device(tty)==tty else {return nil}
    let ps=Process(),pipe=Pipe()
    ps.executableURL=URL(fileURLWithPath:"/bin/ps")
    ps.arguments=["-t",tty,"-o","tty=,pid=,pgid=,tpgid="]
    ps.standardError=FileHandle.nullDevice
    ps.standardOutput=pipe
    do {try ps.run()} catch {return nil}
    let data=pipe.fileHandleForReading.readDataToEndOfFile()
    ps.waitUntilExit()
    guard ps.terminationStatus==0 else {return nil}
    return job(String(decoding:data,as:UTF8.self),tty:tty){pid in
        var path=[CChar](repeating:0,count:4096)
        guard proc_pidpath(pid,&path,4096)>0 else {return nil}
        return String(cString:path)
    }
}

typealias Desc=NSAppleEventDescriptor
func code(_ key:String)->OSType {
    precondition(key.utf8.count==4)
    return key.utf8.reduce(0){($0<<8)|OSType($1)}
}
func object(_ kind:String,_ form:String,_ value:Desc,in container:Desc = .null())->Desc {
    let r=Desc.record()
    r.setDescriptor(Desc(typeCode:code(kind)),forKeyword:code("want"))
    r.setDescriptor(Desc(enumCode:code(form)),forKeyword:code("form"))
    r.setDescriptor(value,forKeyword:code("seld"))
    r.setDescriptor(container,forKeyword:code("from"))
    return r.coerce(toDescriptorType:code("obj "))!
}
func prop(_ key:String,_ parent:Desc = .null())->Desc {
    object("prop","prop",Desc(typeCode:code(key)),in:parent)
}
func ttySpec(_ terminal:Terminal)->Desc {
    switch terminal {
    case .iterm:return prop("Stty",prop("Wcsn",prop("Crwn")))
    case .apple:return prop("ttty",prop("tcnt",object("cwin","indx",Desc(int32:1))))
    }
}
struct Reader {
    let app:NSRunningApplication
    let terminal:Terminal
    var current:Bool {
        !app.isTerminated && app.isActive && NSWorkspace.shared.frontmostApplication?.processIdentifier==app.processIdentifier
    }
    func selected(_ ask:Bool=false)->String? {
        guard current else {return nil}
        let target=Desc(processIdentifier:app.processIdentifier)
        guard let addr=target.aeDesc,
            AEDeterminePermissionToAutomateTarget(addr,code("core"),code("getd"),ask)==noErr,current else {return nil}
        let event=Desc(eventClass:code("core"),eventID:code("getd"),targetDescriptor:target,returnID:-1,transactionID:0)
        event.setParam(ttySpec(terminal),forKeyword:code("----"))
        guard let reply=try? event.sendEvent(options:[.waitForReply,.neverInteract],timeout:0.45),
            (reply.paramDescriptor(forKeyword:code("errn"))?.int32Value ?? 0)==0,
            let value=reply.paramDescriptor(forKeyword:code("----"))?.stringValue,current else {return nil}
        return device(value)
    }
    func matches(_ expected:Job,_ tty:String)->Bool{
        selected()==tty && foregroundJob(tty)==expected && current
    }
    func action(_ op:String,_ expected:Job,_ tty:String,_ label:String="")->Bool {
        guard AXIsProcessTrusted() else {return false}
        let host=AXUIElementCreateApplication(app.processIdentifier)
        guard let focused=element(host,"AXFocusedUIElement"),
              ["AXTextArea","AXTerminal"].contains(attr(focused,"AXRole") as? String ?? "") else {return false}
        func valid()->Bool {
            guard matches(expected,tty),let next=element(host,"AXFocusedUIElement") else {return false}
            return CFEqual(focused,next)
        }
        if op=="--voice" {
            guard let menu=element(host,"AXMenuBar") else {return false}
            let items=children(menu).filter{attr($0,"AXTitle") as? String=="Edit"}
                .flatMap(children).flatMap(children).filter {
                    isDictation(attr($0,"AXTitle") as? String) && attr($0,"AXEnabled") as? Bool==true
                }
            guard items.count==1,valid() else {return false}
            return AXUIElementPerformAction(items[0],"AXPress" as CFString) == .success
        }
        if op=="--check" {return valid()}
        // Only prefill. No clipboard, Return or invocation of an existing draft.
        let command:String
        if op=="--shell", expected.app=="Shell",let text=commands[label] {command=text}
        else if op=="--model", expected.app != "Shell" {command="/model"}
        else {return false}
        guard valid() else {return false}
        for character in command.utf16 {
            guard current,
                let down=CGEvent(keyboardEventSource:nil,virtualKey:0,keyDown:true),
                let up=CGEvent(keyboardEventSource:nil,virtualKey:0,keyDown:false) else {return false}
            down.flags=[];up.flags=[]
            down.keyboardSetUnicodeString(stringLength:1,unicodeString:[character])
            up.keyboardSetUnicodeString(stringLength:1,unicodeString:[character])
            down.postToPid(app.processIdentifier);up.postToPid(app.processIdentifier)
        }
        return true
    }
}
func isDictation(_ label:String?)->Bool {
    ["Start Dictation…","Start Dictation...","Start Dictation"].contains(label ?? "")
}
func attr(_ node:AXUIElement,_ key:String)->CFTypeRef? {
    AXUIElementSetMessagingTimeout(node,0.07)
    var value:CFTypeRef?
    guard AXUIElementCopyAttributeValue(node,key as CFString,&value) == .success else {return nil}
    return value
}
func element(_ node:AXUIElement,_ key:String)->AXUIElement? {
    guard let value=attr(node,key),CFGetTypeID(value)==AXUIElementGetTypeID() else {return nil}
    return (value as! AXUIElement)
}
func children(_ node:AXUIElement)->[AXUIElement] {
    attr(node,"AXChildren") as? [AXUIElement] ?? []
}

#if TEST
let rows="ttys003 421 421 456\nttys003 456 456 456\nttys003 457 456 456\nttys001 234 234 234"
let chosen=job(rows,tty:"ttys003"){$0==457 ? "/usr/bin/codex":"/bin/node"}
precondition(chosen?.line=="Codex\t457")
precondition(job(rows,tty:"ttys003"){_ in "/path/claude"}==nil)
precondition(job(rows,tty:"ttys003"){$0==421 ? "/path/claude":"/bin/zsh"}==nil)
precondition(job(rows,tty:"ttys001"){_ in "/path/claude"}?.line=="Claude\t234")
precondition(provider("/path/claude-helper")==nil && provider("/bin/codex-cli")==nil)
precondition(device("/dev/ttys001")=="ttys001" && device("ttys001,ttys002")==nil)
precondition(isDictation("Start Dictation…") && !isDictation("Stop Dictation…"))
for term in [Terminal.apple,.iterm] {
    let desc=ttySpec(term)
    precondition(desc.forKeyword(code("seld"))?.typeCodeValue==code(term == .iterm ? "Stty":"ttty"))
}
precondition(job("ttys001 12 12 12",tty:"ttys001"){_ in "/bin/zsh"} == Job(app:"Shell",pid:12))
precondition(job("ttys001 12 12 12\nttys001 13 12 12",tty:"ttys001"){_ in "/bin/zsh"} == nil)
precondition(commands.count==8 && commands.values.allSatisfy{!$0.contains("\n") && !$0.contains("\r")})
print("PASS TerminalFocus selected TTY descriptors, foreground group, provider PID, ambiguity, background process and exact dictation label")
#else
let args=Array(CommandLine.arguments.dropFirst())
let ask=args==["--request-access"]
let shell=args.count==2 && args[0]=="--shell" && commands[args[1]] != nil
guard args.isEmpty || ask || shell || (args.count==3 && ["--voice","--model","--check"].contains(args[0])) else {exit(2)}
let query=args.isEmpty || ask
guard let app=NSWorkspace.shared.frontmostApplication,let terminal=Terminal(rawValue:app.bundleIdentifier ?? "") else {exit(query ? 0:1)}
let reader=Reader(app:app,terminal:terminal)
let name=terminal == .iterm ? "iTerm":"Terminal"
guard let tty=reader.selected(ask) else {
    if query && reader.current { print("Shell\t0\t"+name) }
    exit(query ? 0:1)
}
let selectedJob=foregroundJob(tty)
guard reader.current else {exit(query ? 0:1)}
if query {
    let line=selectedJob.flatMap{$0.app=="Shell" ? nil : $0.line} ?? "Shell\t0"
    print(line+"\t"+name+" "+tty.dropFirst(4))
    exit(0)
}
guard let active=selectedJob else {exit(1)}
if shell {
    guard active.app=="Shell",reader.action("--shell",active,tty,args[1]) else {exit(1)}
} else {
    guard active.app != "Shell", active.app==args[1], String(active.pid)==args[2], reader.action(args[0],active,tty) else {exit(1)}
}
print("ok")
#endif
