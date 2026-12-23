import AppKit
import ApplicationServices

func combination(_ spec:String)->(CGKeyCode,CGEventFlags)? {
    var parts=spec.components(separatedBy:"+").map{$0.trimmingCharacters(in:.whitespaces).uppercased()}
    guard let key=parts.popLast() else{return nil}
    let letters:[CGKeyCode]=[0,11,8,2,14,3,5,4,34,38,40,37,46,45,31,35,12,15,1,17,32,9,13,7,16,6]
    let fn:[CGKeyCode]=[122,120,99,118,96,97,98,100,101,109,103,111,105,107,113,106,64,79,80,90]
    var flags=CGEventFlags()
    for name in parts {
        switch name {
        case "CONTROL":flags.insert(.maskControl)
        case "ALT":flags.insert(.maskAlternate)
        case "SHIFT":flags.insert(.maskShift)
        case "COMMAND":flags.insert(.maskCommand)
        default:return nil
        }
    }
    if key.hasPrefix("F"),let n=Int(key.dropFirst()),(1...fn.count).contains(n){return(fn[n-1],flags)}
    guard !flags.isEmpty else{return nil}
    if key=="SPACE"{return(49,flags)}
    guard key.utf8.count==1,let b=key.utf8.first,(65...90).contains(b) else{return nil}
    return(letters[Int(b-65)],flags)
}
func dictate(_ args:[String],_ id:String)->String? {
    if args==["codex-dictate"],id=="com.openai.codex" {return "Command+Shift+D"}
    if args==["claude-dictate"],id=="com.anthropic.claudefordesktop" {return "Command+D"}
    return nil
}
#if TEST
precondition(dictate(["codex-dictate"],"com.openai.codex")=="Command+Shift+D")
precondition(dictate(["claude-dictate"],"com.anthropic.claudefordesktop")=="Command+D")
precondition(dictate(["claude-dictate"],"com.openai.codex")==nil)
precondition(combination("Alt+Shift+B")?.0==11 && combination("Control+Shift+D")?.0==2)
precondition(combination("F12")?.0==111 && combination("Return")==nil && combination("A")==nil)
#else
let args=Array(CommandLine.arguments.dropFirst())
guard let app=NSWorkspace.shared.frontmostApplication,let id=app.bundleIdentifier?.lowercased() else{exit(1)}
let spec:String
if args==["like"],id=="com.spotify.client" {spec="Alt+Shift+B"}
else if let shortcut=dictate(args,id){spec=shortcut}
else if args.count==2,args[0]=="voice",["com.openai.codex","com.anthropic.claudefordesktop","com.googlecode.iterm2","com.apple.terminal"].contains(id){spec=args[1]}
else {exit(1)}
guard let (code,flags)=combination(spec),AXIsProcessTrusted(),
      let down=CGEvent(keyboardEventSource:nil,virtualKey:code,keyDown:true),
      let up=CGEvent(keyboardEventSource:nil,virtualKey:code,keyDown:false),
      app.isActive,!app.isTerminated,NSWorkspace.shared.frontmostApplication?.processIdentifier==app.processIdentifier else {exit(1)}
down.flags=flags
up.flags=flags
down.postToPid(app.processIdentifier)
up.postToPid(app.processIdentifier)
if dictate(args,id) != nil {print("ok")}
#endif
