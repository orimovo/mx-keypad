import AppKit
import ApplicationServices
import Foundation

// The selected app's scripting dictionary defines each descriptor.
enum Provider:String {
    case iterm = "com.googlecode.iterm2"
    case apple = "com.apple.Terminal"
    var newEvent:(String,String) { self == .apple ? ("core","dosc") : ("Itrm","nwwn") }
    var currentWindow:Desc {
        self == .apple ? object("cwin","indx",Desc(int32:1)) : property("Crwn",of:.null())
    }
    func selectedTab(_ win:Desc)->Desc { property(self == .apple ? "tcnt":"Crtb",of:win) }
    func selectedTTY(_ win:Desc)->Desc {
        self == .apple ? property("ttty",of:selectedTab(win)) : property("Stty",of:property("Wcsn",of:win))
    }
}
func safeTitle(_ value:String?)->String? {
    guard let value else {return nil}
    // Only explicit "title" reads window labels. Drop control characters, bidi
    // overrides and unusual line separators, and limit output to a single line.
    let text=String(value.prefix(512)).replacingOccurrences(of:#"[\p{C}\p{Z}\s]+"#,with:" ",options:.regularExpression)
        .trimmingCharacters(in:.whitespacesAndNewlines)
    let result=String(text.unicodeScalars.prefix(96))
    return result.isEmpty ? nil:result
}
typealias Desc = NSAppleEventDescriptor
enum Problem: Error { case unavailable, access }
func code(_ key: String) -> OSType {
    precondition(key.utf8.count == 4)
    return key.utf8.reduce(0) { ($0 << 8) | OSType($1) }
}
func object(_ kind: String, _ form: String, _ value: Desc, in container: Desc = .null()) -> Desc {
    let r=Desc.record()
    r.setDescriptor(Desc(typeCode:code(kind)), forKeyword:code("want"))
    r.setDescriptor(Desc(enumCode:code(form)), forKeyword:code("form"))
    r.setDescriptor(value, forKeyword:code("seld"))
    r.setDescriptor(container, forKeyword:code("from"))
    return r.coerce(toDescriptorType:code("obj "))!
}
func property(_ key:String, of item:Desc) -> Desc {
    object("prop","prop",Desc(typeCode:code(key)),in:item)
}
func all(_ kind:String, in container:Desc = .null()) -> Desc {
    let ordinal=Desc(descriptorType:code("abso"),data:Desc(typeCode:code("all ")).data)!
    return object(kind,"indx",ordinal,in:container)
}
func members(_ value:Desc) -> [Desc] {
    if value.descriptorType != code("list") { return [value] }
    return (0..<value.numberOfItems).compactMap { value.atIndex($0+1) }.flatMap(members)
}
struct WindowID: Equatable {
    let pid:pid_t
    let number:Int32
    var token:Int64 { Int64(pid)<<32 | Int64(number) }
    init?(pid:pid_t,number:Int32) {
        guard pid>0, number>0 else {return nil}
        self.pid=pid
        self.number=number
    }
    init?(_ text:String) {
        guard let token=Int64(text),token>0,String(token)==text,
              let number=Int32(exactly:token & 0xffffffff) else {return nil}
        self.init(pid:Int32(token >> 32),number:number)
    }
    func line(tty:String?,busy:[Bool?]) -> String {
        let status=busy.contains(true) ? "running" : busy.isEmpty || busy.contains(nil) ? "unknown" : "idle"
        var label="Win \(number)"
        if let tty, tty.range(of:#"^/dev/ttys[0-9]{1,6}\z"#,options:.regularExpression) != nil {
            label="TTY "+String(tty.dropFirst(9))
        }
        return "\(token)\t\(label)\t\(status)"
    }
}
// Window listing never requests command arguments, titles or terminal contents.
func device(_ raw:String?) -> String? {
    guard let raw, raw.range(of:#"^(/dev/)?ttys[0-9]{1,6}\z"#,options:.regularExpression) != nil else {return nil}
    return raw.hasPrefix("/dev/") ? String(raw.dropFirst(5)) : raw
}
func parseJobs(_ text:String) -> [String:Bool] {
    let shells:Set<String>=["sh","bash","zsh","fish","ksh","tcsh","csh","dash","nu","xonsh","pwsh"]
    var jobs=[String:Bool]()
    for line in text.split(whereSeparator:{$0.isNewline}) {
        let fields=line.split(whereSeparator:{$0.isWhitespace})
        guard fields.count>=4,let tty=device(String(fields[0])),
              let group=Int32(fields[1]), group>0, group==Int32(fields[2]) else {continue}
        let name=fields[3].drop(while:{$0=="-"})
        jobs[tty]=(jobs[tty] ?? false) || !shells.contains(String(name))
    }
    return jobs
}
func foregroundJobs(_ devices:Set<String>) -> [String:Bool] {
    let valid=devices.compactMap(device)
    guard !valid.isEmpty else {return [:]}
    let ps=Process(), pipe=Pipe()
    ps.executableURL=URL(fileURLWithPath:"/bin/ps")
    ps.arguments=["-t",valid.joined(separator:","),"-o","tty=,pgid=,tpgid=,ucomm="]
    ps.standardOutput=pipe
    ps.standardError=FileHandle.nullDevice
    do {try ps.run()} catch {return [:]}
    let data=pipe.fileHandleForReading.readDataToEndOfFile()
    ps.waitUntilExit()
    guard ps.terminationStatus==0 else {return [:]}
    return parseJobs(String(decoding:data,as:UTF8.self))
}
struct Terminal {
    let app:NSRunningApplication
    let target:Desc
    let provider:Provider
    init(_ app:NSRunningApplication,provider:Provider,request:Bool) throws {
        guard !app.isTerminated,app.bundleIdentifier==provider.rawValue else {throw Problem.unavailable}
        self.provider=provider
        self.app=app
        target=Desc(processIdentifier:app.processIdentifier)
        guard let descriptor=target.aeDesc else {throw Problem.unavailable}
        let result=AEDeterminePermissionToAutomateTarget(descriptor,code("****"),code("****"),request)
        if result == -1743 || result == -1744 {throw Problem.access}
        if result != noErr {throw Problem.unavailable}
    }
    func send(_ spec:Desc?=nil,set value:Desc?=nil,command:(String,String)?=nil) throws -> Desc {
        guard !app.isTerminated else {throw Problem.unavailable}
        let event=Desc(eventClass:code(command?.0 ?? "core"),eventID:code(command?.1 ?? (value==nil ? "getd":"setd")),
                       targetDescriptor:target,returnID:-1,transactionID:0)
        if let spec {event.setParam(spec,forKeyword:code("----"))}
        if let value {event.setParam(value,forKeyword:code("data"))}
        let reply=try event.sendEvent(options:[.waitForReply,.neverInteract],timeout:1)
        let error=reply.paramDescriptor(forKeyword:code("errn"))?.int32Value ?? 0
        if error == -1743 {throw Problem.access}
        guard error==0 else {throw Problem.unavailable}
        if let result=reply.paramDescriptor(forKeyword:code("----")) {return result}
        if value != nil || command != nil {return .null()}
        throw Problem.unavailable
    }
    // iTerm returns its own object specifier. Its alternate ID may be a string,
    // even though the public window ID used for keypad tokens is numeric.
    func windows() throws -> [(WindowID,Desc)] {
        let specs=members(try send(all("cwin")))
        return try specs.map { win in
            guard win.descriptorType==code("obj "),
                  let id=WindowID(pid:app.processIdentifier,number:try send(property("ID  ",of:win)).int32Value)
            else {throw Problem.unavailable}
            return (id,win)
        }.sorted{$0.0.number<$1.0.number}
    }
    var front:Bool {
        !app.isTerminated && app.isActive && NSWorkspace.shared.frontmostApplication?.processIdentifier==app.processIdentifier
    }
    func title()->String? {
        guard front else {return nil}
        let win=provider.currentWindow
        let tab=provider.selectedTab(win)
        for spec in [property("titl",of:tab),property("pnam",of:win)] {
            guard front else {return nil}
            if let name=safeTitle(try? send(spec).stringValue),front {return name}
        }
        return nil
    }
    func list() throws -> [String] {
        if provider == .apple {
            return try windows().map { id,win in
                let selected=device(try? send(provider.selectedTTY(win)).stringValue)
                let flags=(try? send(property("busy",of:all("ttab",in:win)))).map(members) ?? []
                let jobs=flags.map{$0.coerce(toDescriptorType:code("bool"))?.booleanValue}
                return id.line(tty:selected.map{"/dev/"+$0},busy:jobs)
            }
        }
        var rows=[(WindowID,String?,Set<String>)]()
        for (id,win) in try windows() {
            let selected=device(try? send(provider.selectedTTY(win)).stringValue)
            let sessions=all("Trms",in:all("Trmt",in:win))
            let ttys=(try? send(property("Stty",of:sessions))).map(members) ?? []
            var devices=Set(ttys.compactMap {device($0.stringValue)})
            if let selected {devices.insert(selected)}
            rows.append((id,selected,devices))
        }
        let jobs=foregroundJobs(Set(rows.flatMap{$0.2}))
        return rows.map { id,selected,devices in
            id.line(tty:selected.map{"/dev/"+$0},busy:devices.map{jobs[$0]})
        }
    }
    func newWindow() throws {
        // Terminal's core/dosc accepts an omitted direct parameter. Never
        // supply script text, a command argument or a target tab.
        _ = try send(command:provider.newEvent)
        guard app.isActive || app.activate(options:[]) else {throw Problem.unavailable}
    }
    func focus(_ id:WindowID) throws {
        guard id.pid==app.processIdentifier,let win=try windows().first(where:{$0.0==id})?.1,
              try send(property("ID  ",of:win)).int32Value==id.number else {throw Problem.unavailable}
        let mini=property("pmnd",of:win)
        if try send(mini).booleanValue {_ = try send(mini,set:Desc(boolean:false))}
        if provider == .apple {_ = try send(property("pisf",of:win),set:Desc(boolean:true))}
        else {_ = try send(win,command:("Itrm","slct"))}
        guard !app.isTerminated, try send(property("ID  ",of:win)).int32Value==id.number,
              app.isActive || app.activate(options:[]) else {throw Problem.unavailable}
    }
}

#if TEST
func test() {
    let id=WindowID(pid:314,number:42)!
    precondition(WindowID(String(id.token))==id && WindowID(pid:315,number:42) != id)
    for bad in ["0","-1","42","4294967296","01","314:42","1;exit","9223372036854775808"] {precondition(WindowID(bad)==nil)}
    precondition(id.line(tty:"/dev/ttys003",busy:[false,true]).hasSuffix("\tTTY 003\trunning"))
    precondition(id.line(tty:"/dev/ttys021",busy:[false]).hasSuffix("\tTTY 021\tidle"))
    for text in ["/dev/ttys1234\n","/dev/ttys004\tunexpected","other",nil] {
        precondition(id.line(tty:text,busy:[nil,false]).hasSuffix("\tWin 42\tunknown"))
    }
    precondition(device("/dev/ttys003")=="ttys003" && device("ttys008")=="ttys008")
    for text in ["ttys1,ttys2","/dev/ttys123\n","ttys4 -e","/dev/console",nil] {precondition(device(text)==nil)}
    let jobs=parseJobs("""
       ttys003 123 456 -zsh
       ttys003 456 456 ssh
       ttys004 401 401 fish
       ttys004 402 401 node
       ttys005 501 501 -bash
       ttys005 501 501 cat
       ttys006 601 -1 vim
       ttys007 bad bad cat
       """)
    precondition(jobs==["ttys003":true,"ttys004":false,"ttys005":true])
    let spec=object("cwin","ID  ",Desc(string:"window-1"))
    precondition(spec.descriptorType==code("obj "))
    precondition(spec.forKeyword(code("want"))?.typeCodeValue==code("cwin"))
    precondition(spec.forKeyword(code("form"))?.enumCodeValue==code("ID  "))
    precondition(spec.forKeyword(code("seld"))?.stringValue=="window-1")
    precondition(all("Trmt",in:spec).forKeyword(code("seld"))?.descriptorType==code("abso"))
    let sample=Desc.list()
    sample.insert(Desc(boolean:false),at:1)
    sample.insert(Desc(boolean:true),at:2)
    precondition(members(sample).map{$0.booleanValue}==[false,true])
    let nested=Desc.list()
    nested.insert(sample,at:1)
    precondition(members(nested).map{$0.booleanValue}==[false,true])
    precondition(Provider.apple.newEvent == ("core","dosc"))
    precondition(Provider.iterm.newEvent == ("Itrm","nwwn"))
    precondition(Provider.apple.selectedTTY(spec).forKeyword(code("seld"))?.typeCodeValue==code("ttty"))
    precondition(Provider.iterm.selectedTTY(spec).forKeyword(code("seld"))?.typeCodeValue==code("Stty"))
    precondition(Provider.apple.selectedTab(spec).forKeyword(code("seld"))?.typeCodeValue==code("tcnt"))
    precondition(Provider.iterm.selectedTab(spec).forKeyword(code("seld"))?.typeCodeValue==code("Crtb"))
    precondition(safeTitle("  foo\tbar\n\u{202e}project\r ")=="foo bar project")
    precondition(safeTitle("\u{0}\n") == nil && safeTitle(nil)==nil)
    precondition(safeTitle(String(repeating:"x",count:200))?.count==96)
    print("PASS: Terminal and iTerm2 descriptors, sanitized titles, tty validation and foreground jobs, window object IDs, list descriptors, separate processes, busy aggregation, safe labels, invalid and stale tokens")
}
test()
#else
let options=Array(CommandLine.arguments.dropFirst())
let provider:Provider=options.first=="--apple" ? .apple:.iterm
let args=provider == .apple ? Array(options.dropFirst()):options
let creating=args==["new"]
let readingTitle=args==["title"]
let terminalBundle=provider.rawValue
let apps=NSRunningApplication.runningApplications(withBundleIdentifier:terminalBundle)
if creating && apps.isEmpty {
    let workspace=NSWorkspace.shared
    guard let terminal=workspace.urlForApplication(withBundleIdentifier:terminalBundle) else {exit(1)}
    workspace.openApplication(at:terminal,configuration:.init()) { _,error in
        exit(error==nil ? 0 : 1)
    }
    RunLoop.current.run(until:Date(timeIntervalSinceNow:10))
    exit(1)
}
let listing=args==["list"] || args==["list","--request-access"]
let focus=args.count==2 && args[0]=="focus" ? WindowID(args[1]) : nil
guard listing || creating || readingTitle || focus != nil else {exit(2)}
guard let app=apps.first(where:{(!readingTitle || $0.isActive) && (focus==nil || $0.processIdentifier==focus?.pid)}) else {exit(listing || readingTitle ? 0 : 1)}
// Apple's permission check can block. Keep the main thread available.
DispatchQueue.global(qos:.userInitiated).async {
    do {
        let terminal=try Terminal(app,provider:provider,request:args==["list","--request-access"])
        if readingTitle {if let title=terminal.title(){print(title)}}
        else if creating {try terminal.newWindow()}
        else if let focus {try terminal.focus(focus)}
        else {for line in try terminal.list() {print(line)}}
        exit(0)
    } catch Problem.access {
        if readingTitle {exit(0)}
        if listing {print("0\tAccess\tunknown");exit(0)}
        exit(3)
    } catch {
        if readingTitle {exit(0)}
        if listing {print("0\tRetry\tunknown");exit(0)}
        exit(1)
    }
}
dispatchMain()
#endif
