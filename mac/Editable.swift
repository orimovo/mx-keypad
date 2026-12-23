import AppKit
import ApplicationServices

func secure(_ sub:String)->Bool {
    sub.lowercased().contains("secure") || sub.lowercased().contains("password")
}
func allowed(_ role:String,_ sub:String,_ enabled:Bool,_ editable:Bool)->Bool {
    guard enabled,!secure(sub) else{return false}
    return ["AXTextArea","AXTextField","AXComboBox","AXGroup","AXWebArea"].contains(role) && editable
}
#if TEST
precondition(secure("AXSecureTextField") && secure("password") && !secure(""))
precondition(allowed("AXTextArea","",true,true))
precondition(!allowed("AXTextField","AXSecureTextField",true,true))
precondition(!allowed("AXTextField","",false,true))
precondition(!allowed("AXTextArea","",true,false))
precondition(!allowed("AXButton","",true,true))
#else
func attr(_ el:AXUIElement,_ key:String)->CFTypeRef? {
    var value:CFTypeRef?
    guard AXUIElementCopyAttributeValue(el,key as CFString,&value) == .success else{return nil}
    return value
}
func check()->String {
    guard AXIsProcessTrusted() else{return "access"}
    guard let front=NSWorkspace.shared.frontmostApplication else{return "off"}
    let app=AXUIElementCreateApplication(front.processIdentifier)
    AXUIElementSetMessagingTimeout(app,0.1)
    guard let v=attr(app,"AXFocusedUIElement"),CFGetTypeID(v)==AXUIElementGetTypeID() else{return "off"}
    let el=v as! AXUIElement
    AXUIElementSetMessagingTimeout(el,0.08)
    guard let role=attr(el,"AXRole") as? String else{return "off"}
    let sub=attr(el,"AXSubrole") as? String ?? ""
    if secure(sub) || secure(role) {return "secure"}
    var writable=DarwinBoolean(false)
    AXUIElementIsAttributeSettable(el,kAXValueAttribute as CFString,&writable)
    let editable=writable.boolValue || (attr(el,"AXEditable") as? Bool)==true
    guard allowed(role,sub,(attr(el,"AXEnabled") as? Bool) != false,editable),
          front.isActive,!front.isTerminated else{return "off"}
    return "input"
}
while let request=readLine(),request=="check" {
    autoreleasepool { print(check());fflush(stdout) }
}
#endif
