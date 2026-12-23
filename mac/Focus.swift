import AppKit
import ApplicationServices

enum App: String {
    case codex = "Codex", claude = "Claude"
    init?(bundle: String?) {
        switch bundle {
        case "com.openai.codex": self = .codex
        case "com.anthropic.claudefordesktop": self = .claude
        default: return nil
        }
    }

    // Parse known application routes only. Never pass through a URL or query.
    func identifier(_ raw: String?) -> String? {
        guard let raw, raw.utf8.count < 2048, let url = URLComponents(string: raw),
              url.user == nil, url.password == nil, url.port == nil else {return nil}
        let origin = (url.scheme ?? "") + "://" + (url.host ?? "")
        var parts = url.path.split(separator: "/").map(String.init)
        switch (self,origin) {
        case (.codex,"codex://threads"):
            guard parts.count == 1 else {return nil}
        case (.codex,"app://-"), (.codex,"https://chatgpt.com"):
            if parts.first == "codex" {parts.removeFirst()}
            guard parts.count == 2, ["local","thread","threads","chat"].contains(parts[0]) else {return nil}
        case (.claude,"claude://code") where parts == ["continue"]:
            let sessions = (url.queryItems ?? []).filter {$0.name == "session"}
            guard sessions.count == 1, let id = sessions.first?.value else {return nil}
            parts = [id]
        case (.claude,"https://claude.ai"), (.claude,"app://-"):
            guard parts.count == 2, ["chat","code","epitaxy"].contains(parts[0]) else {return nil}
        case (.claude,"claude://chat"):
            guard parts.count == 1 else {return nil}
        default: return nil
        }
        guard let last = parts.last else {return nil}
        if self == .claude, last.matches(#"local_[a-zA-Z0-9-]{1,64}"#) {return last}
        return UUID(uuidString:last)?.uuidString.lowercased()
    }

    func model(_ raw:String) -> String? {
        var label=raw
        if label.hasPrefix("Model: ") {label.removeFirst(7)}
        let pieces=label.components(separatedBy:" · ")
        guard pieces.count==1 || (pieces.count==2 && Level.parse(pieces[1]) != nil) else {return nil}
        let pattern = self == .codex ?
            #"(?i:GPT[- ][0-9](?:\.[0-9])?(?:[- ](?:Astra|Codex|Pro|Mini|Nano|Max)){0,2}|o[1-9](?:-mini)?)"# :
            #"(?i:(?:Claude )?(?:Opus|Sonnet|Haiku)(?: [0-9](?:\.[0-9])?)?(?: \(1M\))?)"#
        return pieces[0].matches(pattern) ? pieces[0] : nil
    }
    func approval(_ raw:String) -> String? {
        var label=raw
        let prefix=["Approval mode: ","Permission mode: ","Permissions: "].first{raw.hasPrefix($0)}
        if let prefix {label.removeFirst(prefix.count)}
        let options=self == .codex ?
            ["ask for approval","approve for me","full access","default permissions","read-only","custom","custom · auto-review","managed"] :
            ["ask before edits","accept edits","edit automatically","bypass permissions","auto mode"]
        guard options.contains(label.lowercased()) ||
              (prefix != nil && ["auto","default","plan","plan mode","read only"].contains(label.lowercased())) else {return nil}
        return label
    }

    func title(_ raw:String?) -> String? {
        guard var text=raw, text.utf8.count <= 768,
              !text.unicodeScalars.contains(where: {CharacterSet.controlCharacters.contains($0) || CharacterSet.newlines.contains($0)})
        else {return nil}
        text=text.trimmingCharacters(in:.whitespaces)
        for separator in [" — "," – "," - "," | "] {
            let suffix=separator+rawValue, prefix=rawValue+separator
            if self == .codex {
                if text.hasSuffix(separator+"ChatGPT") {text.removeLast(separator.count+7)}
                if text.hasPrefix("ChatGPT"+separator) {text.removeFirst(separator.count+7)}
            }
            if text.hasSuffix(suffix) {text.removeLast(suffix.count)}
            if text.hasPrefix(prefix) {text.removeFirst(prefix.count)}
        }
        let generic=["","claude","claude code","claude desktop","codex","chatgpt","settings","preferences",
                     "new chat","new conversation","new thread","new session","code","chat","home","chats","projects","cowork"]
        guard text.count <= 180, !generic.contains(text.lowercased()), !text.contains("://"),
              !text.hasPrefix("/"), !text.hasPrefix("~/") else {return nil}
        return text
    }
}

extension String {
    func matches(_ pattern:String) -> Bool {
        range(of:"^("+pattern+")\\z",options:.regularExpression) != nil
    }
}

// An action must use the exact ref emitted by a previous read. No fuzzy title
// matching, implicit fallback to another chat, or caller-provided UI labels.
struct Reference {
    let app:App, kind:String, value:String
    init?(_ app:App, _ input:String, action:Action?=nil) {
        if input=="none" && action == .speech {
            self.app=app
            kind="none"
            value=""
            return
        }
        let parts=input.components(separatedBy:"\t")
        guard parts.count==2, !parts[1].isEmpty else {return nil}
        switch parts[0] {
        case "title": guard app.title(parts[1])==parts[1] else {return nil}
        case "id": guard UUID(uuidString:parts[1]) != nil ||
            (app == .claude && parts[1].matches(#"local_[a-zA-Z0-9-]{1,64}"#)) else {return nil}
        default: return nil
        }
        self.app=app
        kind=parts[0]
        value=parts[1]
    }
    func matches(_ line:String) -> Bool {
        if kind=="none" {return line==app.rawValue+"\tnone"}
        return Array(line.components(separatedBy:"\t").prefix(3)) == [app.rawValue,kind,value]
    }
}

enum Level:String,CaseIterable {
    case minimal="Minimal", low="Low", medium="Medium", high="High", extra="Extra High", max="Max", ultra="Ultra"
    static let names=["effort","reasoning effort","thinking effort","thinking level","reasoning level"]
    static func parse(_ raw:String) -> Level? {
        var text=raw.lowercased()
        for name in names {
            if text.hasPrefix(name+": ") {text.removeFirst(name.count+2);break}
            if text.hasSuffix(" "+name) {text.removeLast(name.count+1);break}
        }
        if ["xhigh","extra-high"].contains(text) {return .extra}
        return allCases.first{$0.rawValue.lowercased()==text}
    }
    static func button(_ labels:[String],id:String?) -> Level? {
        let marker=id?.matches(#"(?i:(?:composer[-_])?(?:reasoning[-_]|thinking[-_])?effort(?:[-_](?:selector|button|picker|trigger))?)"#) == true
        let named=labels.contains { raw in
            let text=raw.lowercased()
            return names.contains { text==$0 || text=="select "+$0 || text.hasPrefix($0+": ") || text.hasSuffix(" "+$0) }
        }
        let levels=Set(labels.compactMap(parse))
        let safe=labels.allSatisfy { raw in
            let text=raw.lowercased()
            return text.isEmpty || parse(raw) != nil || names.contains { text==$0 || text=="select "+$0 }
        }
        guard safe,(marker || named),levels.count==1 else {return nil}
        return levels.first
    }
    func next(_ choices:[Level]) -> Level? {
        let offered=Set(choices)
        guard choices.count>1, offered.count==choices.count, offered.contains(self) else {return nil}
        let ordered=Self.allCases.filter(offered.contains)
        guard let i=ordered.firstIndex(of:self) else {return nil}
        return i+1 < ordered.count ? ordered[i+1] : offered.contains(.low) ? .low : ordered[0]
    }
}

// Chat collaboration modes only. Permission modes belong to the approval
// picker. Do not use a generic shortcut that can cycle through access levels.
enum ChatMode {
    static func parse(_ raw:String) -> String? {
        var text=raw.lowercased()
        for prefix in ["mode: ","chat mode: ","collaboration mode: "] where text.hasPrefix(prefix) {
            text.removeFirst(prefix.count)
            break
        }
        switch text {
        case "default","default mode": return "Default"
        case "plan","plan mode": return "Plan"
        case "chat","chat mode": return "Chat"
        default:return nil
        }
    }
    static func toggle(_ labels:[String],role:String?,checked:Bool?) -> String? {
        guard ["AXCheckBox","AXToggleButton"].contains(role),let checked,
              !labels.isEmpty,labels.allSatisfy({["plan mode","toggle plan mode"].contains($0.lowercased())}) else {return nil}
        return checked ? "Plan":"Default"
    }
}

enum Action:String {
    case compact="--compact", cycle="--cycle", model="--model", mode="--mode", approval="--approval", speech="--speech"
    func selector(_ app:App,_ labels:[String],id:String?) -> String? {
        let text=labels.filter{!$0.isEmpty}
        guard !text.isEmpty else {return nil}
        switch self {
        case .compact:
            let exact=["compact context","compact conversation","compact chat","compact thread","compact conversation history","compact context now","/compact"]
            guard text.allSatisfy({exact.contains($0.lowercased())}) else {return nil}
            return "ok"
        case .speech:
            guard text.allSatisfy({["dictate","dictate a message","start dictation"].contains($0.lowercased())}) else {return nil}
            return "dictation"
        case .approval:
            let names=["change permissions","permissions","approval mode","permission mode","select permission mode"]
            guard text.allSatisfy({names.contains($0.lowercased()) || app.approval($0) != nil}) else {return nil}
            return "opened"
        case .mode:
            let names=["mode","chat mode","select mode","change mode","collaboration mode"]
            guard text.allSatisfy({names.contains($0.lowercased()) || ChatMode.parse($0) != nil}) else {return nil}
            let modes=Set(text.filter{$0.lowercased() != "chat mode" || text.count==1}.compactMap(ChatMode.parse))
            return modes.count==1 ? modes.first:nil
        case .model:
            let names=["model","change model","select model","choose model"]
            guard text.allSatisfy({names.contains($0.lowercased()) || app.model($0) != nil}) else {return nil}
            let models=Set(text.compactMap(app.model))
            return models.count==1 ? models.first : nil
        case .cycle:
            return Level.button(text,id:id)?.rawValue
        }
    }
    func choice(_ app:App,_ value:String) -> String? {
        switch self {
        case .mode: return ChatMode.parse(value)
        case .model: return app.model(value)
        case .cycle: return Level.parse(value)?.rawValue
        case .approval,.speech,.compact: return nil
        }
    }
    func next(_ current:String,_ ordered:[String]) -> String? {
        guard ordered.count>=2,let index=ordered.firstIndex(of:current),
              Set(ordered.map{$0.lowercased()}).count==ordered.count else {return nil}
        switch self {
        case .mode:
            guard ordered.count==2,ordered.contains("Plan"),
                  ordered.contains("Default") || ordered.contains("Chat") else {return nil}
            return ordered[1-index]
        case .model: return ordered[(index+1)%ordered.count]
        case .cycle: return Level.parse(current)?.next(ordered.compactMap(Level.parse))?.rawValue
        case .approval,.speech,.compact: return nil
        }
    }
}

struct Selection {
    let app: App
    var ids=Set<String>(), titles=Set<String>()
    var models=Set<String>(), modes=Set<String>(), efforts=Set<String>(), approvals=Set<String>()
    mutating func document(_ raw:String?) {
        if let id=app.identifier(raw) {ids.insert(id)}
    }
    mutating func addTitle(_ raw:String?) {
        if let title=app.title(raw) {titles.insert(title)}
    }
    // Only called for buttons directly in the focused composer. Match full
    // known selector labels, never scrape arbitrary label text or input values.
    mutating func selector(_ raw:String?) {
        guard let raw, raw.utf8.count <= 80 else {return}
        var text=raw.trimmingCharacters(in:.whitespaces)
        for prefix in ["Model: ","Effort: ","Reasoning effort: ","Mode: ","Permission mode: "] where text.hasPrefix(prefix) {
            text.removeFirst(prefix.count)
        }
        if let model=app.model(raw) {models.insert(model)}
        else if let approval=app.approval(raw) {approvals.insert(approval)}
        else if let level=Level.parse(raw) {
            efforts.insert(level.rawValue)
        } else if let mode=ChatMode.parse(raw) {
            modes.insert(mode)
        } else if text.matches(#"(?i:agent|auto|auto mode)"#) {
            modes.insert(text)
        }
    }
    var line:String {
        let prefix=app.rawValue+"\t"
        let ref:String
        if ids.count == 1 {ref="id\t"+ids.first!}
        else if ids.isEmpty && titles.count == 1 {ref="title\t"+titles.first!}
        else {return prefix+"none"}
        var fields=[models,modes,efforts].map { $0.count==1 ? $0.first! : "-" }
        if approvals.count==1 {fields.append(approvals.first!)}
        return prefix+ref+(fields.allSatisfy{$0=="-"} ? "" : "\t"+fields.joined(separator:"\t"))
    }
}

typealias Node=AXUIElement

// All queries are read-only. Never enable Electron's accessibility mode,
// request trust, inspect message text or read any text input's value.
final class Reader {
    let limit:TimeInterval
    init(seconds:TimeInterval=0.42) {limit=ProcessInfo.processInfo.systemUptime+seconds}
    var active:Bool {ProcessInfo.processInfo.systemUptime < limit}

    func attr(_ node:Node,_ name:String) -> CFTypeRef? {
        guard active else {return nil}
        var result:CFTypeRef?
        AXUIElementSetMessagingTimeout(node,0.045)
        guard AXUIElementCopyAttributeValue(node,name as CFString,&result) == .success else {return nil}
        return result
    }
    func string(_ node:Node,_ key:String) -> String? {
        let value=attr(node,key)
        return (value as? URL)?.absoluteString ?? (value as? String)
    }
    func element(_ node:Node,_ key:String) -> Node? {
        guard let value=attr(node,key), CFGetTypeID(value)==AXUIElementGetTypeID() else {return nil}
        return (value as! Node)
    }
    func children(_ node:Node,maximum:Int=24) -> [Node] {
        guard active else {return []}
        var result:CFArray?
        AXUIElementSetMessagingTimeout(node,0.045)
        guard AXUIElementCopyAttributeValues(node,"AXChildren" as CFString,0,maximum,&result) == .success else {return []}
        return result as? [Node] ?? []
    }
    func selected(_ node:Node, tab:Bool) -> Bool {
        if attr(node,"AXSelected") as? Bool == true {return true}
        if tab {return attr(node,"AXValue") as? Bool == true}
        let value=attr(node,"AXCurrent")
        return value as? Bool == true || ["true","page","location"].contains(value as? String ?? "")
    }
    func composer(_ app:Node, visit:(Node)->Void) {
        guard var focus=element(app,"AXFocusedUIElement"),
              ["AXTextArea","AXTextField"].contains(string(focus,"AXRole")) else {return}
        for _ in 0..<10 {
            guard let parent=element(focus,"AXParent"),
                  let role=string(parent,"AXRole"),["AXGroup","AXToolbar","AXForm"].contains(role) else {return}
            focus=parent
            let names=[string(parent,"AXIdentifier"),string(parent,"AXDOMIdentifier")]
            let classes=attr(parent,"AXDOMClassList") as? [String] ?? []
            let named=names.contains(where:{$0?.matches(#"(?i:(?:chat-|prompt-)?composer(?:-form|-controls|-container)?|chat-input|prompt-form)"#) == true})
            guard named || classes.contains(where:{$0.matches(#"composer-[a-zA-Z0-9_-]{6}"#)}) else {continue}
            var pending=children(parent).map{($0,0)}
            var i=0
            while i<pending.count && i<70 && active {
                let (child,depth)=pending[i]
                i+=1
                let role=string(child,"AXRole")
                if ["AXButton","AXPopUpButton","AXMenuButton","AXCheckBox","AXToggleButton"].contains(role) {visit(child)}
                else if depth<10 && ["AXToolbar","AXGroup"].contains(role) {
                    pending.append(contentsOf:children(child).map{($0,depth+1)})
                }
            }
            return
        }
    }
    func planToggle(_ button:Node) -> String? {
        let role=string(button,"AXRole")
        guard ["AXCheckBox","AXToggleButton"].contains(role) else {return nil}
        return ChatMode.toggle(labels(button).filter{!$0.isEmpty},role:role,checked:attr(button,"AXValue") as? Bool)
    }
    func read(_ provider:App,pid:pid_t) -> String {
        var result=Selection(app:provider)
        let app=AXUIElementCreateApplication(pid)
        guard let window=element(app,"AXFocusedWindow"),
              string(window,"AXRole")=="AXWindow" else {return result.line}
        result.document(string(window,"AXDocument"))
        result.addTitle(string(window,"AXTitle"))
        composer(app) { button in
            if let mode=planToggle(button) {result.modes.insert(mode);return}
            let names=labels(button)
            if let mode=Action.mode.selector(provider,names,id:nil) {result.modes.insert(mode);return}
            names.forEach{result.selector($0)}
        }
        if result.ids.isEmpty {navigation(window,&result)}
        return result.line
    }
    func navigation(_ window:Node, _ result:inout Selection) {
        var queue=[(window,0,false)], index=0
        while active && index<queue.count && index<140 {
            let (node,depth,nav)=queue[index]
            index+=1
            guard let role=string(node,"AXRole") else {continue}
            let sub=string(node,"AXSubrole") ?? ""
            let tab=role=="AXTab" || sub=="AXTabButton"
            if tab || (nav && ["AXLink","AXHeading","AXRow","AXButton"].contains(role)) {
                if selected(node,tab:tab) {
                    result.document(string(node,"AXURL"))
                    result.addTitle(string(node,"AXTitle") ?? string(node,"AXDescription"))
                }
                continue
            }
            if role=="AXWebArea" {
                let route=string(node,"AXURL")
                if result.app == .codex {
                    // The desktop shell has a generic window title. Embedded browser
                    // pages must never supply chat identity, even on chatgpt.com.
                    guard let route,let url=URLComponents(string:route),
                          url.scheme=="app",url.host=="-",url.user==nil,url.port==nil else {continue}
                    result.document(route)
                    if url.path=="/index.html" {result.addTitle(string(node,"AXTitle"))}
                } else {
                    result.document(string(node,"AXDocument") ?? route)
                }
            }
            let sidebar=nav || ["AXLandmarkNavigation","AXSidebar","AXSourceList"].contains(sub)
            let container=["AXWindow","AXGroup","AXTabGroup","AXToolbar","AXSplitGroup","AXScrollArea","AXWebArea"].contains(role)
            guard depth<12,queue.count<160,
                  container || (sidebar && ["AXList","AXOutline","AXTable"].contains(role)),
                  !["AXLandmarkMain","AXDocumentArticle","AXApplicationLog","AXApplicationChat","AXDocumentRegion"].contains(sub)
            else {continue}
            for child in children(node) {queue.append((child,depth+1,sidebar))}
        }
    }
}

// Every action must be explicit. Bind both presses to
// the original frontmost process, focused window, exact chat and composer.
// No keyboard input, coordinates, unrelated menus, or app activation.
extension Reader {
    func labels(_ node:Node) -> [String] {
        [string(node,"AXTitle"),string(node,"AXDescription")].compactMap{$0}
    }
    func emptyComposer(_ app:Node,window:Node) -> Bool {
        guard let focus=element(app,"AXFocusedUIElement"),
              ["AXTextArea","AXTextField"].contains(string(focus,"AXRole")),
              attr(focus,"AXNumberOfCharacters") as? Int == 0 else {return false}
        let title=string(window,"AXTitle")?.lowercased() ?? ""
        return ["new chat","new thread","new conversation","new session"].contains(title)
    }
    func menu(_ button:Node) -> Node? {
        let linked=attr(button,"AXLinkedUIElements") as? [Node] ?? []
        let candidates=(children(button)+linked).filter {["AXMenu","AXList","AXListBox"].contains(string($0,"AXRole"))}
        guard let first=candidates.first,candidates.allSatisfy({CFEqual(first,$0)}) else {return nil}
        return first
    }
    func menuTarget(_ menu:Node,from current:String,action:Action,provider:App) -> (String,Node)? {
        let items=children(menu)
        guard (2...16).contains(items.count) else {return nil}
        var offered=[String:Node](), order=[String]()
        for node in items {
            let role=string(node,"AXRole")
            if role=="AXSeparator" {continue}
            guard ["AXMenuItem","AXRadioButton","AXMenuItemRadio","AXListBoxOption"].contains(role),
                  let enabled=attr(node,"AXEnabled") as? Bool else {return nil}
            if !enabled {continue}
            let text=labels(node).filter{!$0.isEmpty}
            let values=Set(text.compactMap{action.choice(provider,$0)})
            guard text.allSatisfy({action.choice(provider,$0) != nil}),values.count==1,
                  let level=values.first,offered[level]==nil else {return nil}
            let marked=attr(node,"AXSelected") as? Bool == true || !(string(node,"AXMenuItemMarkChar") ?? "").isEmpty
            if marked && level != current {return nil}
            order.append(level)
            offered[level]=node
        }
        guard let next=action.next(current,order),let node=offered[next] else {return nil}
        return (next,node)
    }
    func perform(_ action:Action,_ front:NSRunningApplication,ref:Reference) -> String? {
        let pid=front.processIdentifier, app=AXUIElementCreateApplication(pid)
        guard let window=element(app,"AXFocusedWindow") else {return nil}
        func sameWindow() -> Bool {
            guard active,!front.isTerminated,front.bundleIdentifier.flatMap({App(bundle:$0)})==ref.app,
                  NSWorkspace.shared.frontmostApplication?.processIdentifier==pid,
                  let now=element(app,"AXFocusedWindow"),CFEqual(window,now) else {return false}
            return true
        }
        func sameChat() -> Bool {
            sameWindow() && ref.matches(read(ref.app,pid:pid)) &&
                (ref.kind != "none" || (action == .speech && emptyComposer(app,window:window))) && sameWindow()
        }
        func value(_ button:Node) -> String? {
            if action == .mode,let mode=planToggle(button) {return mode}
            let id=string(button,"AXIdentifier") ?? string(button,"AXDOMIdentifier")
            return action.selector(ref.app,labels(button),id:id)
        }
        func press(_ node:Node) -> Bool {
            var owner:pid_t=0
            guard AXUIElementGetPid(node,&owner) == .success,owner==pid,
                  attr(node,"AXEnabled") as? Bool == true,sameWindow() else {return false}
            return AXUIElementPerformAction(node,"AXPress" as CFString) == .success
        }
        guard sameChat() else {return nil}
        if action == .compact {
            // Never type a slash command, send Return, or read or replace a draft.
            // Only invoke a native action or a suggestion already linked to the
            // focused composer. Embedded browser and transcript buttons are out of scope.
            func targets()->[Node] {
                var candidates=[Node]()
                func include(_ node:Node) {
                    guard value(node)=="ok",attr(node,"AXEnabled") as? Bool==true,
                          !candidates.contains(where:{CFEqual($0,node)}) else {return}
                    candidates.append(node)
                }
                if let bar=element(app,"AXMenuBar") {
                    for group in children(bar) where ["Chat","Conversation","Thread"].contains(string(group,"AXTitle")) {
                        if let popup=menu(group) {
                            for entry in children(popup,maximum:96) where string(entry,"AXRole")=="AXMenuItem" {
                                include(entry)
                            }
                        }
                    }
                }
                if !candidates.isEmpty {return candidates}
                var inComposer=false
                composer(app) { control in
                    inComposer=true
                    if string(control,"AXRole")=="AXButton" {include(control)}
                }
                if inComposer,let field=element(app,"AXFocusedUIElement"),
                   attr(field,"AXNumberOfCharacters") as? Int==0,let popup=menu(field) {
                    for item in children(popup) where ["AXMenuItem","AXListBoxOption"].contains(string(item,"AXRole")) {
                        include(item)
                    }
                }
                return candidates
            }
            let first=targets()
            guard first.count==1,sameChat() else {return nil}
            let checked=targets()
            guard checked.count==1,CFEqual(checked[0],first[0]),sameChat(),value(first[0])=="ok",
                  press(first[0]) else {return nil}
            return "ok"
        }
        var matches=[(Node,String)]()
        composer(app) { button in
            guard let candidate=value(button) else {return}
            let popup=["AXPopUpButton","AXMenuButton"].contains(string(button,"AXRole")) ||
                attr(button,"AXHasPopup") as? Bool == true ||
                ["true","menu","listbox"].contains(string(button,"AXHasPopup")) ||
                ["menu","listbox"].contains(string(button,"AXPopupValue")) ||
                (action != .approval && attr(button,"AXExpanded") as? Bool == false)
            if action == .speech {
                if !popup && string(button,"AXRole")=="AXButton" {matches.append((button,candidate))}
            } else if popup || (action == .mode && planToggle(button) != nil) {matches.append((button,candidate))}
        }
        guard matches.count==1,let (button,current)=matches.first,
              attr(button,"AXExpanded") as? Bool != true, menu(button)==nil,
              sameChat(),value(button)==current else {return nil}
        let toggle=action == .mode && planToggle(button)==current
        guard press(button) else {return nil}
        if toggle {
            let next=current=="Plan" ? "Default":"Plan"
            for _ in 0..<12 where active {
                Thread.sleep(forTimeInterval:0.025)
                guard sameWindow() else {return nil}
                if planToggle(button)==next && sameChat(){return next}
            }
            return nil
        }
        if action == .speech {return current}
        for _ in 0..<12 where active {
            Thread.sleep(forTimeInterval:0.025)
            guard sameWindow() else {return nil}
            if action == .approval {
                if attr(button,"AXExpanded") as? Bool == true || menu(button) != nil {return current}
                continue
            }
            guard action == .cycle || action == .model || action == .mode else {return nil}
            guard let popup=menu(button) else {continue}
            guard let (next,item)=menuTarget(popup,from:current,action:action,provider:ref.app),sameChat(),
                  let present=menu(button),CFEqual(present,popup),
                  let (latest,confirmed)=menuTarget(present,from:current,action:action,provider:ref.app),
                  latest==next,CFEqual(confirmed,item),value(button)==current,press(item) else {return nil}
            for _ in 0..<12 where active {
                Thread.sleep(forTimeInterval:0.025)
                guard sameWindow() else {return nil}
                if value(button)==next && sameChat() {return next}
            }
            return nil
        }
        return nil
    }
}


// Use the app's own recording controls. A normal Send button never qualifies
// as a combined recording action. The client requests draft submission only
// after a separate review press for the same conversation.
enum Voice:String {
    case start, cancel, finish, send, draft, transcribing
    static func label(_ label:String,provider:App?=nil)->Voice? {
        let text=label.trimmingCharacters(in:.whitespacesAndNewlines).lowercased()
        switch (provider,text) {
        case (.codex,"start dictating"),(.codex,"dictate prompt"),(.claude,"dictate message"),(.claude,"start voice input"):return .start
        case (.codex,"stop dictating"),(.claude,"stop voice input"):return .finish
        case (.claude,"cancel voice input"):return .cancel
        default:break
        }
        switch text {
        case "dictate","dictate a message","start dictation":return .start
        case "cancel dictation","discard dictation","starting dictation; click to cancel":return .cancel
        case "finish dictation and submit","finish dictation and send","transcribe and send":return .send
        case "stop dictation","finish dictation":return .finish
        case "send message","send","submit prompt":return .draft
        case "cancel transcription":return .transcribing
        default:return nil
        }
    }
    static func state(_ keys:Set<Voice>)->String {
        if keys.contains(.transcribing){return "processing"}
        let suffix=keys.contains(.cancel) ? "+cancel" : ""
        if keys.contains(.send){return "send"+suffix}
        if keys.contains(.finish){return "finish"+suffix}
        if keys.contains(.cancel){return "cancel"}
        if keys.contains(.draft){return "draft"}
        return keys.contains(.start) ? "ready":""
    }
}

extension Reader {
    func voiceControl(_ node:Node,_ provider:App)->Voice?{
        guard let role=string(node,"AXRole"),["AXButton","AXCheckBox","AXToggleButton"].contains(role),
              attr(node,"AXEnabled") as? Bool != false else {return nil}
        let names=labels(node)+[string(node,"AXHelp") ?? ""]
        let found=Set(names.compactMap{Voice.label($0,provider:provider)})
        guard found.count==1,let result=found.first else {return nil}
        if result == .start && attr(node,"AXValue") as? Bool == true {return nil}
        return result
    }

    // Search up from the edit field so a long conversation cannot exhaust
    // the scan before reaching its controls. Never inspect draft contents.
    func nearby(_ app:Node,_ provider:App)->(Node,[Voice:Node])? {
        guard let field=element(app,"AXFocusedUIElement"),
              ["AXTextArea","AXTextField"].contains(string(field,"AXRole")),
              string(field,"AXSubrole") != "AXSecureTextField" else {return nil}
        let hint=(string(field,"AXPlaceholderValue") ?? "").lowercased()
        let prompt=provider == .codex ? ["ask codex","ask anything","ask for follow-up changes","send a message"] : ["reply to claude","how can i help","message claude","ask claude"]
        var branch=field, buttons=[Voice:[Node]](),tools=false
        var identified=prompt.contains(where:{hint.hasPrefix($0)})
        for _ in 0..<10 {
            guard let parent=element(branch,"AXParent"),
                  ["AXGroup","AXToolbar","AXForm","AXScrollArea"].contains(string(parent,"AXRole")) else {break}
            let classes=attr(parent,"AXDOMClassList") as? [String] ?? []
            let id=string(parent,"AXDOMIdentifier") ?? ""
            if ["composer","chat-input","prompt-form","chat-composer"].contains(id) ||
                classes.contains(where:{$0=="composer" || $0.hasPrefix("composer-")}) {identified=true}
            var nodes=children(parent).filter{!CFEqual($0,branch)},i=0
            while i<nodes.count && i<80 && active {
                let n=nodes[i];i+=1
                guard let role=string(n,"AXRole") else {continue}
                if ["AXTextField","AXTextArea","AXList","AXTable","AXWebArea"].contains(role){return nil}
                if ["AXButton","AXCheckBox","AXToggleButton","AXMenuButton","AXPopUpButton"].contains(role){
                    if labels(n).contains(where:{provider.model($0) != nil || provider.approval($0) != nil || $0.hasPrefix("Model: ") || $0=="Change permissions"}){tools=true}
                    if let v=voiceControl(n,provider){buttons[v,default:[]].append(n)}
                }else if ["AXGroup","AXToolbar"].contains(role){nodes+=children(n)}
            }
            guard active,i==nodes.count,buttons.values.allSatisfy({$0.count==1}) else {return nil}
            if (identified || tools) && (tools || buttons.keys.contains(where:{$0 != .draft})){
                return (field,buttons.compactMapValues{$0.first})
            }
            branch=parent
        }
        return nil
    }
    func systemDictate(_ app:Node,_ field:Node,valid:()->Bool)->Bool {
        guard let bar=element(app,"AXMenuBar") else {return false}
        let items=children(bar).filter{string($0,"AXTitle")=="Edit"}.flatMap{children($0)}.flatMap{children($0,maximum:96)}
        let matches=items.filter{["Start Dictation…","Start Dictation...","Start Dictation"].contains(string($0,"AXTitle") ?? "")}
        guard matches.count==1,let item=matches.first,attr(item,"AXEnabled") as? Bool==true,
              valid(),let current=element(app,"AXFocusedUIElement"),CFEqual(field,current) else {return false}
        return AXUIElementPerformAction(item,"AXPress" as CFString) == .success
    }

    // Chromium may report focus on the web area itself. Walk only structural
    // containers, skipping messages, navigation, side panels and user text.
    func voiceButtons(_ window:Node,provider:App)->[Voice:Node] {
        // Prefer controls belonging to the focused composer in a long chat.
        if let owner=element(window,"AXParent"),string(owner,"AXRole")=="AXApplication" {
            if let (_,hits)=nearby(owner,provider),!hits.isEmpty{return hits}
            var local=[Voice:[Node]]()
            composer(owner){button in if let v=voiceControl(button,provider){local[v,default:[]].append(button)}}
            if !local.isEmpty && local.values.allSatisfy({$0.count==1}) && active {
                return local.compactMapValues{$0.first}
            }
        }
        let containers:Set<String>=["AXWindow","AXGroup","AXScrollArea","AXWebArea","AXToolbar","AXSplitGroup","AXForm","AXTabGroup","AXLayoutArea"]
        var pending:[(Node,Int)]=[(window,0)], i=0
        var hits=[Voice:[Node]]()
        var hasPrompt=false, hasTools=false, hasComposer=false
        while i<pending.count && i<320 && active {
            let (node,depth)=pending[i];i+=1
            guard let role=string(node,"AXRole") else {continue}
            if ["AXTextArea","AXTextField"].contains(role) {
                let prompt=labels(node)+[string(node,"AXPlaceholderValue") ?? ""]
                if role=="AXTextArea" || prompt.contains(where:{$0=="Prompt" || $0.hasPrefix("Ask ")}){hasPrompt=true}
                continue
            }
            if ["AXButton","AXCheckBox","AXToggleButton","AXPopUpButton","AXMenuButton"].contains(role){
                let names=labels(node)
                if names.contains(where:{$0=="Talk to Claude" || $0=="Add" || $0=="Change permissions" || $0.hasPrefix("Model: ") || provider.model($0) != nil || provider.approval($0) != nil}){hasTools=true}
                if let v=voiceControl(node,provider){hits[v,default:[]].append(node)}
                continue
            }
            guard depth<28,containers.contains(role) else {continue}
            if role=="AXGroup" || role=="AXToolbar" {
                let name=string(node,"AXDescription") ?? string(node,"AXTitle") ?? ""
                if ["Chat messages","Activity panel","Sidebar","Navigation","Message actions","Session tools","Notifications"].contains(name) || name.hasPrefix("Message "){continue}
                let classes=attr(node,"AXDOMClassList") as? [String] ?? []
                if classes.contains(where:{$0.hasPrefix("messageList-") || $0.hasPrefix("conversationTurn-") || $0.hasPrefix("transcript-")}){continue}
                if classes.contains(where:{$0.hasPrefix("composer-") || $0=="composer"}) || name=="Composer" {hasComposer=true}
                if ["AXLandmarkNavigation","AXDocumentArticle","AXApplicationLog","AXApplicationChat"].contains(string(node,"AXSubrole")){continue}
            }
            pending.append(contentsOf:children(node).reversed().map{($0,depth+1)})
        }
        guard active,i==pending.count,hasComposer || (hasPrompt && hasTools) || (hits[.cancel] != nil && (hits[.send] != nil || hits[.finish] != nil)) else {return [:]}
        guard hits.values.allSatisfy({$0.count==1}) else {return [:]}
        return hits.compactMapValues{$0.first}
    }
    func voicePress(_ request:Voice,front:NSRunningApplication,provider:App,ref:Reference)->Bool {
        let pid=front.processIdentifier,app=AXUIElementCreateApplication(pid)
        guard let window=element(app,"AXFocusedWindow") else {return false}
        func valid()->Bool {
            guard active,!front.isTerminated,NSWorkspace.shared.frontmostApplication?.processIdentifier==pid,
                  let now=element(app,"AXFocusedWindow"),CFEqual(window,now) else {return false}
            return ref.matches(read(provider,pid:pid))
        }
        guard valid(),request != .transcribing else {return false}
        let buttons=voiceButtons(window,provider:provider)
        guard let target=buttons[request] else {
            guard request == .start,buttons.keys.allSatisfy({$0 == .draft}),
                  let (field,local)=nearby(app,provider),local.keys.allSatisfy({$0 == .draft}) else {return false}
            return systemDictate(app,field,valid:valid)
        }
        let state=Voice.state(Set(buttons.keys))
        if request == .draft && (ref.kind=="none" || state != "draft"){return false}
        if request == .start && !["ready","draft"].contains(state){return false}
        if request == .send && !state.hasPrefix("send"){return false}
        if request == .finish && !state.hasPrefix("finish"){return false}
        var owner:pid_t=0
        guard valid(),voiceControl(target,provider)==request,attr(target,"AXEnabled") as? Bool == true,
              AXUIElementGetPid(target,&owner) == .success,owner==pid,
              NSWorkspace.shared.frontmostApplication?.processIdentifier==pid else {return false}
        return AXUIElementPerformAction(target,"AXPress" as CFString) == .success
    }
}

#if TEST
precondition(App.claude.identifier("https://claude.ai/epitaxy/local_123-abc")=="local_123-abc")
precondition(Voice.label("Dictate prompt",provider:.codex) == .start && Voice.label("Dictate prompt",provider:.claude)==nil)
precondition(Voice.label("Start voice input",provider:.claude) == .start && Voice.label("Talk to Claude",provider:.claude)==nil)
precondition(Voice.state([.draft,.start])=="draft")
precondition(Voice.state([.cancel,.finish,.draft])=="finish+cancel")
precondition(Voice.state([.send,.cancel,.finish])=="send+cancel")
precondition(Voice.state([.transcribing,.send])=="processing")
precondition(Voice.label("Finish dictation and submit") == .send)
precondition(Voice.label("Stop") == nil && Voice.label("Cancel") == nil && Voice.label("Talk to Claude") == nil)
precondition(Voice.label("Stop dictation") == .finish && Voice.label("Cancel dictation") == .cancel)
print("PASS: dictation state, direct send, separate review, cancel and unrelated controls")

let uuid="00000000-0000-4000-8000-000000000009"
precondition(App(bundle:"com.openai.codex")==App.codex)
precondition(App(bundle:"com.anthropic.claudefordesktop")==App.claude)
precondition(App(bundle:"com.apple.Safari")==nil && App(bundle:"com.openai.codex.beta")==nil)
var c=Selection(app:.codex)
for url in ["https://example.org/chat/"+uuid,"claude://chat/"+uuid,"app://-/chat/oops","file:///chat/"+uuid] {c.document(url)}
for text in ["Settings","Codex","New thread","/private/a","a\tb","b\nc","https://example.org",String(repeating:"z",count:181)] {c.addTitle(text)}
precondition(c.line=="Codex\tnone")
c.addTitle("Fix cache — Codex")
c.addTitle("Codex - Fix cache")
precondition(c.line=="Codex\ttitle\tFix cache")
c.addTitle("Other thread")
precondition(c.line=="Codex\tnone")
c.document("codex://threads/"+uuid)
c.document("app://-/local/"+uuid)
c.selector("unrecognized")
c.selector("Read\tonly")
c.selector("Mode: This is a long sentence")
precondition(c.line=="Codex\tid\t"+uuid)
c.selector("GPT-5.4")
c.selector("Plan")
c.selector("Effort: High")
precondition(c.line=="Codex\tid\t"+uuid+"\tGPT-5.4\tPlan\tHigh")
c.selector("GPT-5.2")
precondition(c.line=="Codex\tid\t"+uuid+"\t-\tPlan\tHigh")
c.document("codex://threads/00000000-0000-4000-8000-000000000008")
precondition(c.line=="Codex\tnone")
var a=Selection(app:.claude)
a.document("claude://code/continue?session=local_123-abc&session=local_123")
a.document("claude://code/continue?session=local_123%0A")
precondition(a.line=="Claude\tnone")
a.document("claude://code/continue?session=local_123-abc")
a.selector("Model: Opus 4.7")
precondition(a.line=="Claude\tid\tlocal_123-abc\tOpus 4.7\t-\t-")
let ref=Reference(.codex,"id\t"+uuid)!
precondition(ref.matches("Codex\tid\t"+uuid+"\t-\t-\tLow"))
precondition(!ref.matches("Claude\tid\t"+uuid) && !ref.matches("Codex\ttitle\t"+uuid))
precondition(!ref.matches("Codex\tid\t"+uuid+"x") && !ref.matches("Codex\tunavailable"))
precondition(Reference(.claude,"id\tlocal_abc") != nil && Reference(.codex,"id\tlocal_abc")==nil)
precondition(App.codex.title("Fix cache — ChatGPT")=="Fix cache")
for bad in ["none","title\t","title\tChatGPT","title\tother\tLow","id\t111","title\tunsafe\n"] {
    precondition(Reference(.codex,bad)==nil)
}
precondition(Level.button(["High"],id:nil)==nil)
precondition(Level.button(["High","Delete"],id:"effort")==nil)
precondition(Level.button(["Low","Reasoning effort"],id:nil)==Level.low)
precondition(Level.button(["High"],id:"composer-effort-selector")==Level.high)
precondition(Level.button(["High","Low"],id:"effort")==nil)
precondition(Level.button(["High effort"],id:nil)==Level.high)
precondition(Level.button(["Thinking level: XHigh"],id:nil)==Level.extra)
precondition(Level.parse("Set effort to low")==nil)
precondition(Level.low.next([.high,.low,.medium])==Level.medium)
precondition(Level.medium.next([.medium,.max])==Level.max)
precondition(Level.max.next([.low,.medium,.max])==Level.low)
precondition(Level.high.next([.medium,.high])==Level.medium)
precondition(Level.high.next([.low,.medium])==nil && Level.high.next([.high])==nil)
precondition(Level.high.next([.low,.high,.high])==nil)
var selection=Selection(app:.codex)
selection.addTitle("Test")
selection.selector("Ask for approval")
precondition(selection.line=="Codex\ttitle\tTest\t-\t-\t-\tAsk for approval")
precondition(Action.model.selector(.codex,["GPT-5.4 · High","Select model"],id:nil)=="GPT-5.4")
precondition(Action.model.selector(.claude,["Model: Opus 4.7"],id:nil)=="Opus 4.7")
precondition(Action.model.selector(.codex,["GPT-6.3-Astra · Medium"],id:nil)=="GPT-6.3-Astra")
precondition(Action.model.selector(.claude,["Claude Sonnet 5.6"],id:nil)=="Claude Sonnet 5.6")
for provider in [App.codex,App.claude] {
    precondition(Action.compact.selector(provider,["Compact conversation","/compact"],id:nil)=="ok")
    for bad in ["Send","/compact now","Compact and send","Compact view","Context","Delete","Confirm",""] {
        precondition(Action.compact.selector(provider,[bad],id:nil)==nil)
    }
    precondition(Action.compact.selector(provider,["Compact context","Send"],id:nil)==nil)
    precondition(Reference(provider,"none",action:.compact)==nil)
}
print("PASS: exact compaction actions, model labels and missing chat")
precondition(Action.model.next("GPT-5.4",["GPT-5.2","GPT-5.4"])=="GPT-5.2")
precondition(Action.model.next("GPT-5.4",["GPT-5.4","GPT-5.4"])==nil)
for provider in [App.codex,App.claude] {
    precondition(Action.mode.selector(provider,["Mode: Default","Select mode"],id:nil)=="Default")
    precondition(Action.mode.selector(provider,["Plan mode","Chat mode"],id:nil)=="Plan")
    precondition(Action.mode.selector(provider,["Mode: Default","Plan mode"],id:nil)==nil)
    precondition(Action.mode.choice(provider,"Plan mode")=="Plan")
    precondition(Reference(provider,"none",action:.mode)==nil)
    for bad in ["Permission mode: Plan","Approval mode","Allow","Accept edits","Auto","Full access","Bypass permissions","Agent","Send"] {
        precondition(Action.mode.selector(provider,[bad],id:nil)==nil && Action.mode.choice(provider,bad)==nil)
    }
}
precondition(Action.mode.next("Default",["Default","Plan"])=="Plan")
precondition(Action.mode.next("Plan",["Default","Plan"])=="Default")
precondition(Action.mode.next("Plan",["Plan","Chat"])=="Chat")
precondition(Action.mode.next("Default",["Default","Plan","Auto"])==nil)
precondition(Action.mode.next("Plan",["Plan","Agent"])==nil)
precondition(ChatMode.toggle(["Plan mode"],role:"AXCheckBox",checked:false)=="Default")
precondition(ChatMode.toggle(["Toggle plan mode"],role:"AXToggleButton",checked:true)=="Plan")
precondition(ChatMode.toggle(["Plan mode"],role:"AXButton",checked:true)==nil)
precondition(ChatMode.toggle(["Plan mode"],role:"AXCheckBox",checked:nil)==nil)
precondition(ChatMode.toggle(["Plan mode","Approve"],role:"AXCheckBox",checked:true)==nil)
print("PASS: chat mode cycle, plan toggle, unknown and elevated modes rejected")
precondition(Action.speech.selector(.claude,["Start dictation"],id:nil)=="dictation")
precondition(Action.approval.selector(.codex,["Change permissions","Approve for me"],id:nil)=="opened")
for bad in ["Allow","Start voice chat","Dictate and send","Transcribe and send","Buy credits","Send","Upgrade","Confirm"] {
    for action in [Action.model,Action.speech,Action.approval] {
        precondition(action.selector(.codex,[bad],id:nil)==nil)
    }
}
for action in [Action.speech,Action.approval] {
    precondition(action.next("High",["High","Low"])==nil)
    precondition(action.choice(.codex,"Full access")==nil)
}
precondition(Reference(.codex,"none",action:.model)==nil)
precondition(Reference(.codex,"none",action:.speech)?.matches("Codex\tnone")==true)
print("PASS: model cycle, permission opener, dictation allowlist, exact chat guard, effort allowlist, supported cycle and wrap, bundle scope, route validation, ambiguity, title and selector allowlists, TSV")
#else
let args=Array(CommandLine.arguments.dropFirst())
if args.count==3,args[0]=="--voice" {
    DispatchQueue.global().asyncAfter(deadline:.now()+3.5){ _exit(1) }
    guard let front=NSWorkspace.shared.frontmostApplication,let provider=App(bundle:front.bundleIdentifier),
          args[1]==provider.rawValue,AXIsProcessTrusted(),let raw=readLine(),
          let ref=Reference(provider,raw,action:.speech),let command=Voice(rawValue:args[2]),
          Reader(seconds:3.2).voicePress(command,front:front,provider:provider,ref:ref) else {exit(1)}
    print("ok");exit(0)
}
let action=args.count==2 ? Action(rawValue:args[0]) : nil
guard args.isEmpty || action != nil else {exit(2)}
guard let front=NSWorkspace.shared.frontmostApplication,
      let provider=App(bundle:front.bundleIdentifier) else {exit(action != nil ? 1 : 0)}
if let action {
    DispatchQueue.global().asyncAfter(deadline:.now()+2.1) { _exit(1) }
    guard args[1]==provider.rawValue,AXIsProcessTrusted(),let input=readLine(),
          let ref=Reference(provider,input,action:action),
          let response=Reader(seconds:1.85).perform(action,front,ref:ref) else {exit(1)}
    print(response)
    exit(0)
}
guard AXIsProcessTrusted() else {print(provider.rawValue+"\tunavailable");exit(0)}
DispatchQueue.global().asyncAfter(deadline:.now()+1.55) { _exit(0) }
let application=AXUIElementCreateApplication(front.processIdentifier)
let reader=Reader(seconds:0.85)
let voiceWindow=reader.element(application,"AXFocusedWindow")
let voiceState=voiceWindow.map{ Voice.state(Set(reader.voiceButtons($0,provider:provider).keys)) } ?? ""
let line=Reader().read(provider,pid:front.processIdentifier)
if !front.isTerminated, NSWorkspace.shared.frontmostApplication?.processIdentifier==front.processIdentifier {
    if let window=voiceWindow,let now=Reader().element(application,"AXFocusedWindow"),CFEqual(window,now){
        print(line+"\tvoice="+voiceState)
    }
}
#endif
