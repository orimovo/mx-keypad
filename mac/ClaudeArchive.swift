import AppKit
import ApplicationServices

let claudeBundle = "com.anthropic.claudefordesktop"

enum Command:String {
    case archive="--archive", unarchive="--unarchive"
    var wanted:Bool {self == .archive}
    func accepts(_ labels:[String]) -> Bool {
        let name=wanted ? "Archive" : "Unarchive"
        return !labels.isEmpty && labels.allSatisfy {$0==name || $0==name+" session"}
    }
}

struct Target:Decodable {
    let sessionId:String
    let title:String?
    let isArchived:Bool?
    var archived:Bool {isArchived==true}
    static func valid(_ id:String) -> Bool {
        id.hasPrefix("local_") && UUID(uuidString:String(id.dropFirst(6))) != nil
    }
    func matches(_ url:String?) -> Bool {
        guard let url,let parts=URLComponents(string:url),
              parts.scheme=="https",parts.host=="claude.ai",parts.port==nil,
              parts.user==nil,parts.password==nil else {return false}
        return ["/epitaxy/"+sessionId,"/code/"+sessionId].contains(parts.percentEncodedPath)
    }
    func button(_ labels:[String]) -> Bool {
        guard let title,!title.isEmpty else {return false}
        return !labels.isEmpty && labels.allSatisfy{$0=="More options for "+title}
    }
    static func load(_ id:String) -> Target? {
        guard valid(id) else {return nil}
        let fm=FileManager.default
        let base=fm.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/Claude/claude-code-sessions")
        func folders(_ path:URL) -> [URL] {
            ((try? fm.contentsOfDirectory(at:path,includingPropertiesForKeys:[.isDirectoryKey,.isSymbolicLinkKey],options:.skipsHiddenFiles)) ?? []).filter { url in
                guard let attrs=try? url.resourceValues(forKeys:[.isDirectoryKey,.isSymbolicLinkKey]) else {return false}
                return attrs.isDirectory==true && attrs.isSymbolicLink==false
            }
        }
        let records=folders(base).flatMap(folders).map{$0.appendingPathComponent(id+".json")}.filter {fm.fileExists(atPath:$0.path)}
        guard records.count==1,let file=records.first,
              let attrs=try? file.resourceValues(forKeys:[.isRegularFileKey,.isSymbolicLinkKey,.fileSizeKey]),
              attrs.isRegularFile==true,attrs.isSymbolicLink==false,(attrs.fileSize ?? Int.max)<=4_194_304,
              let data=try? Data(contentsOf:file),let target=try? JSONDecoder().decode(Target.self,from:data),
              target.sessionId==id else {return nil}
        return target
    }
}

typealias Node=AXUIElement
func pauseForUI() {RunLoop.current.run(until:Date(timeIntervalSinceNow:0.045))}

final class Controller {
    let command:Command
    let target:Target
    let app:NSRunningApplication
    let root:Node
    let window:Node
    let limit=ProcessInfo.processInfo.systemUptime+1.65
    var active:Bool {ProcessInfo.processInfo.systemUptime<limit}

    static func front() -> NSRunningApplication? {
        guard let front=NSWorkspace.shared.frontmostApplication,
              front.bundleIdentifier==claudeBundle,!front.isTerminated else {return nil}
        return front
    }
    static func attr(_ node:Node,_ key:String) -> CFTypeRef? {
        AXUIElementSetMessagingTimeout(node,0.05)
        var result:CFTypeRef?
        guard AXUIElementCopyAttributeValue(node,key as CFString,&result) == .success else {return nil}
        return result
    }
    static func element(_ node:Node,_ key:String) -> Node? {
        guard let value=attr(node,key),CFGetTypeID(value)==AXUIElementGetTypeID() else {return nil}
        return (value as! Node)
    }
    init?(_ command:Command,_ target:Target) {
        guard let app=Self.front() else {return nil}
        let root=AXUIElementCreateApplication(app.processIdentifier)
        guard let window=Self.element(root,"AXFocusedWindow"),
              Self.attr(window,"AXRole") as? String == "AXWindow",
              Self.attr(window,"AXModal") as? Bool != true else {return nil}
        self.app=app
        self.root=root
        self.window=window
        self.command=command
        self.target=target
    }
    func stillFront() -> Bool {
        guard active,!app.isTerminated,Self.front()?.processIdentifier==app.processIdentifier,
              let now=Self.element(root,"AXFocusedWindow"),CFEqual(window,now),
              Self.attr(window,"AXModal") as? Bool != true else {return false}
        return true
    }
    func text(_ node:Node,_ key:String) -> String? {
        guard active else {return nil}
        let value=Self.attr(node,key)
        return (value as? URL)?.absoluteString ?? (value as? String)
    }
    func role(_ node:Node) -> String {text(node,"AXRole") ?? ""}
    func labels(_ node:Node) -> [String] {
        [text(node,"AXTitle"),text(node,"AXDescription")].compactMap{$0}.filter{!$0.isEmpty}
    }
    func children(_ node:Node) -> [Node] {
        guard active else {return []}
        AXUIElementSetMessagingTimeout(node,0.05)
        var values:CFArray?
        guard AXUIElementCopyAttributeValues(node,"AXChildren" as CFString,0,48,&values) == .success else {return []}
        return values as? [Node] ?? []
    }
    // Follow only layout groups. Do not walk message text, links in chat,
    // embedded artifacts, editors, secondary panes, dialogs or sheets.
    func find(_ base:Node,depth:Int=9,cap:Int=100,match:(Node,String)->Bool) -> [Node] {
        var queue=children(base).map{($0,1)},index=0,found=[Node]()
        while index<queue.count && index<cap && active {
            let (item,d)=queue[index]
            index+=1
            let type=role(item)
            if match(item,type) {found.append(item);continue}
            guard d<depth,queue.count<cap,
                  ["AXGroup","AXScrollArea","AXSplitGroup","AXToolbar","AXTabGroup","AXList","AXOutline"].contains(type),
                  !["AXDocumentArticle","AXApplicationLog","AXLandmarkMain","AXApplicationChat"].contains(text(item,"AXSubrole")) else {continue}
            queue.append(contentsOf:children(item).map{($0,d+1)})
        }
        return found
    }
    func isTarget(_ area:Node) -> Bool {
        role(area)=="AXWebArea" && target.matches(text(area,"AXURL") ?? text(area,"AXDocument"))
    }
    func toolbar(_ area:Node) -> Node? {
        let panes=find(area){node,type in
            type=="AXGroup" && self.labels(node).contains("Primary pane")
        }
        guard panes.count==1 else {return nil}
        let tools=find(panes[0],depth:6){node,type in
            type=="AXToolbar" && self.labels(node).contains("Session tools")
        }
        return tools.count==1 ? tools[0] : nil
    }
    func popup(_ node:Node) -> Bool {
        ["AXPopUpButton","AXMenuButton"].contains(role(node)) && target.button(labels(node))
    }
    func button(_ tools:Node) -> Node? {
        let buttons=find(tools,depth:4){node,_ in self.popup(node)}
        return buttons.count==1 ? buttons.first : nil
    }
    func press(_ node:Node) -> Bool {
        var pid:pid_t=0
        guard active,AXUIElementGetPid(node,&pid) == .success,pid==app.processIdentifier,
              Self.attr(node,"AXEnabled") as? Bool == true,stillFront() else {return false}
        return AXUIElementPerformAction(node,"AXPress" as CFString) == .success
    }
    func focusedMenu() -> Node? {
        guard var node=Self.element(root,"AXFocusedUIElement") else {return nil}
        for _ in 0..<5 {
            if role(node)=="AXMenu" {return node}
            guard ["AXGroup","AXMenuItem"].contains(role(node)),let parent=Self.element(node,"AXParent") else {break}
            node=parent
        }
        return nil
    }
    func menu(_ trigger:Node) -> Node? {
        let linked=Self.attr(trigger,"AXLinkedUIElements") as? [Node] ?? []
        let candidates=(linked+children(trigger)).filter{role($0)=="AXMenu"}
        if let first=candidates.first {return candidates.allSatisfy{CFEqual(first,$0)} ? first : nil}
        guard Self.attr(trigger,"AXExpanded") as? Bool == true else {return nil}
        return focusedMenu()
    }
    func request(_ area:Node) -> Bool {
        guard isTarget(area),let tools=toolbar(area),let trigger=button(tools),
              Self.attr(trigger,"AXExpanded") as? Bool != true,menu(trigger)==nil,focusedMenu()==nil,
              isTarget(area),popup(trigger),press(trigger) else {return false}
        for _ in 0..<10 where active {
            pauseForUI()
            guard stillFront(),isTarget(area),popup(trigger) else {return false}
            guard let popupMenu=menu(trigger) else {continue}
            let items=find(popupMenu,depth:3,cap:48){node,type in
                type=="AXMenuItem" && self.command.accepts(self.labels(node))
            }
            guard items.count==1,let item=items.first,
                  let current=Target.load(target.sessionId),current.archived != command.wanted,
                  current.title==target.title,let stillOpen=menu(trigger),CFEqual(stillOpen,popupMenu),
                  let latest=button(tools),CFEqual(latest,trigger),
                  isTarget(area),command.accepts(labels(item)) else {return false}
            // Never touch confirmation sheets or "Archive anyway".
            return press(item)
        }
        return false
    }
    func area() -> Node? {
        let matches=find(window,cap:120){node,type in type=="AXWebArea" && self.isTarget(node)}
        return matches.count==1 ? matches.first : nil
    }
}

// Opening a session may resume interrupted work. Only use this deep link
// after an explicit request to restore a verified archived Code session.
func openArchived(_ target:Target) -> Bool {
    let application=URL(fileURLWithPath:"/Applications/Claude.app")
    guard target.archived,Target.valid(target.sessionId),
          Bundle(url:application)?.bundleIdentifier==claudeBundle,
          let route=URL(string:"claude://code/continue?session="+target.sessionId) else {return false}
    var ready:Bool?
    NSWorkspace.shared.open([route],withApplicationAt:application,configuration:.init()){ app,error in
        ready=error==nil && app?.bundleIdentifier==claudeBundle
    }
    for _ in 0..<28 where ready==nil {pauseForUI()}
    return ready==true
}

#if TEST
let id="local_00000000-0000-4000-8000-000000000009"
let test=Target(sessionId:id,title:"Fix cache",isArchived:true)
precondition(Target.valid(id) && test.archived)
for bad in ["local_abc","../"+id,id+"?extra",id+"/",id+"\n"] {precondition(!Target.valid(bad))}
for path in ["/epitaxy/","/code/"] {precondition(test.matches("https://claude.ai"+path+id))}
for bad in ["https://claude.ai/chat/"+id,"https://claude.ai/epitaxy/"+id+"a","https://evil.com/epitaxy/"+id,"https://claude.ai@evil.com/code/"+id] {precondition(!test.matches(bad))}
precondition(test.button(["More options for Fix cache"]))
precondition(!test.button(["More options for Another session"]))
precondition(Command.archive.accepts(["Archive","Archive session"]))
precondition(Command.unarchive.accepts(["Unarchive session"]))
for bad in ["Archive anyway","Unarchive","Delete","Archive all","Archive session?","Archive this session"] {precondition(!Command.archive.accepts([bad]))}
precondition(!Command.unarchive.accepts(["Unarchive","Delete"]))
print("PASS: host ID, trusted desktop routes, exact toolbar label, archive/restore, rejection of destructive confirmations")
#else
let args=Array(CommandLine.arguments.dropFirst())
guard args.count==2,let command=Command(rawValue:args[0]),Target.valid(args[1]) else {exit(2)}
DispatchQueue.global().asyncAfter(deadline:.now()+5.4){_exit(1)}
guard AXIsProcessTrusted(),let target=Target.load(args[1]),target.archived != command.wanted else {exit(1)}
if let controller=Controller(command,target),let area=controller.area() {
    guard controller.request(area) else {exit(1)}
    print("requested")
    exit(0)
}
guard command == .unarchive,openArchived(target) else {exit(1)}
for _ in 0..<36 {
    pauseForUI()
    guard let latest=Target.load(args[1]) else {exit(1)}
    if !latest.archived {print("requested");exit(0)}
    if let controller=Controller(command,latest),let area=controller.area(),controller.toolbar(area) != nil {
        guard controller.request(area) else {exit(1)}
        print("requested")
        exit(0)
    }
}
exit(1)
#endif
