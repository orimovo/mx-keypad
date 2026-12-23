import AppKit
import ApplicationServices
import Foundation
import ImageIO
import UniformTypeIdentifiers

let bundleID="com.spotify.client"
typealias Desc=NSAppleEventDescriptor
enum Problem:Error {case unavailable, access}
enum Command:String {
    case status, back, toggle, louder, quieter, mute, unmute, previous, next, rewind, forward, shuffle, `repeat`, open
}
enum TrackStep:String {
    case previous="Prev",next="Next",toggle="PlPs"
    func event(for target:Desc)->Desc {
        Desc(eventClass:code("spfy"),eventID:code(rawValue),targetDescriptor:target,returnID:-1,transactionID:0)
    }
}
func code(_ text:String)->OSType {
    precondition(text.utf8.count==4)
    return text.utf8.reduce(0){($0<<8)|OSType($1)}
}
func property(_ key:String, in parent:Desc = .null())->Desc {
    let r=Desc.record()
    r.setDescriptor(Desc(typeCode:code("prop")),forKeyword:code("want"))
    r.setDescriptor(Desc(enumCode:code("prop")),forKeyword:code("form"))
    r.setDescriptor(Desc(typeCode:code(key)),forKeyword:code("seld"))
    r.setDescriptor(parent,forKeyword:code("from"))
    return r.coerce(toDescriptorType:code("obj "))!
}

// Properties from /Applications/Spotify.app/Contents/Resources/Spotify.sdef.
// Spotify uses pReE for both "shuffling enabled" and "repeating enabled".
enum Field:String {
    case playback="pPlS", volume="pVol", position="pPos", enabled="pReE", shuffle="pShu", loop="pRep"
    case trackID="ID  ", title="pnam", artist="pArt", duration="pDur", artwork="aUrl"
    var descriptor:Desc {
        switch self {
        case .trackID,.title,.artist,.duration,.artwork: return property(rawValue,in:property("pTrk"))
        default: return property(rawValue)
        }
    }
}
protocol Player {
    func get(_ key:Field) throws -> Desc
    func set(_ key:Field,_ value:Desc) throws
    func skip(_ step:TrackStep) throws
}
struct Spotify:Player {
    let app:NSRunningApplication
    let target:Desc
    init(_ app:NSRunningApplication,request:Bool) throws {
        guard app.bundleIdentifier==bundleID,!app.isTerminated else {throw Problem.unavailable}
        self.app=app
        target=Desc(processIdentifier:app.processIdentifier)
        guard let addr=target.aeDesc else {throw Problem.unavailable}
        let result=AEDeterminePermissionToAutomateTarget(addr,code("****"),code("****"),request)
        if result == -1743 || result == -1744 {throw Problem.access}
        guard result==noErr else {throw Problem.unavailable}
    }
    func send(_ event:Desc) throws -> Desc {
        guard !app.isTerminated else {throw Problem.unavailable}
        let reply=try event.sendEvent(options:[.waitForReply,.neverInteract],timeout:0.75)
        let error=reply.paramDescriptor(forKeyword:code("errn"))?.int32Value ?? 0
        if error == -1743 || error == -1744 {throw Problem.access}
        guard error==0 else {throw Problem.unavailable}
        return reply
    }
    func skip(_ step:TrackStep) throws {
        _=try send(step.event(for:target))
    }
    func send(_ key:Field,_ value:Desc?) throws -> Desc {
        let event=Desc(eventClass:code("core"),eventID:code(value==nil ? "getd":"setd"),
                       targetDescriptor:target,returnID:-1,transactionID:0)
        event.setParam(key.descriptor,forKeyword:code("----"))
        if let value {event.setParam(value,forKeyword:code("data"))}
        let reply=try send(event)
        if value != nil {return .null()}
        guard let result=reply.paramDescriptor(forKeyword:code("----")),
            result.descriptorType != code("null"), result.typeCodeValue != code("msng") else {throw Problem.unavailable}
        return result
    }
    func get(_ key:Field) throws -> Desc {try send(key,nil)}
    func set(_ key:Field,_ value:Desc) throws {
        guard [.volume,.position,.shuffle,.loop].contains(key) else {throw Problem.unavailable}
        _=try send(key,value)
    }
}

func field(_ text:String?,limit:Int=40)->String {
    guard let text else {return "-"}
    let clean=String(String.UnicodeScalarView(text.unicodeScalars.prefix(limit*2).map {
        CharacterSet.controlCharacters.contains($0) || CharacterSet.newlines.contains($0) ? " " : $0
    })).split(whereSeparator:{$0.isWhitespace}).joined(separator:" ")
    return clean.isEmpty ? "-" : String(clean.prefix(limit))
}
// Never forward a URL from track metadata. Rebuild the CDN URL from a plain hex key.
let artPrefix="https://i.scdn.co/image/"
func artKey(_ raw:String?)->String? {
    guard let raw,raw.hasPrefix(artPrefix) else {return nil}
    let key=String(raw.dropFirst(artPrefix.count))
    guard (32...64).contains(key.utf8.count),key.utf8.allSatisfy({
        (48...57).contains($0) || (65...70).contains($0) || (97...102).contains($0)
    }) else {return nil}
    return key
}

private let byteLimit=2*1024*1024
private let pixelSize=432
func thumbnail(_ data:Data)->Data? {
    guard !data.isEmpty,data.count<=byteLimit,
          let source=CGImageSourceCreateWithData(data as CFData,[kCGImageSourceShouldCache:false] as CFDictionary),
          let kind=CGImageSourceGetType(source) as String?,
          [UTType.jpeg.identifier,UTType.png.identifier].contains(kind),CGImageSourceGetCount(source)==1,
          let props=CGImageSourceCopyPropertiesAtIndex(source,0,nil) as? [CFString:Any],
          let width=props[kCGImagePropertyPixelWidth] as? Int,
          let height=props[kCGImagePropertyPixelHeight] as? Int,
          (1...2048).contains(width),(1...2048).contains(height),
          let image=CGImageSourceCreateThumbnailAtIndex(source,0,[
              kCGImageSourceCreateThumbnailFromImageAlways:true,kCGImageSourceThumbnailMaxPixelSize:pixelSize,
              kCGImageSourceCreateThumbnailWithTransform:true] as CFDictionary),
          let canvas=CGContext(data:nil,width:pixelSize,height:pixelSize,bitsPerComponent:8,bytesPerRow:0,
              space:CGColorSpaceCreateDeviceRGB(),bitmapInfo:CGImageAlphaInfo.noneSkipLast.rawValue)
          else {return nil}
    // Re-render pixels only, discarding source metadata, colour profiles and embedded previews.
    let side=Double(pixelSize)
    let scale=side/Double(min(image.width,image.height))
    let w=Double(image.width)*scale,h=Double(image.height)*scale
    canvas.draw(image,in:CGRect(x:(side-w)/2,y:(side-h)/2,width:w,height:h))
    let png=NSMutableData()
    guard let output=canvas.makeImage(),
          let destination=CGImageDestinationCreateWithData(png,UTType.png.identifier as CFString,1,nil) else {return nil}
    CGImageDestinationAddImage(destination,output,nil)
    guard CGImageDestinationFinalize(destination),png.length<=1024*1024 else {return nil}
    return png as Data
}

// A single ephemeral session and serial delegate per requested image.
final class ArtworkDownload:NSObject,URLSessionDataDelegate,@unchecked Sendable {
    private var data=Data()
    private let url:URL
    private let done: (Data?)->Void
    init(_ url:URL,done:@escaping (Data?)->Void){self.url=url;self.done=done}
    func start(){
        let config=URLSessionConfiguration.ephemeral
        config.urlCache=nil
        config.httpCookieStorage=nil
        config.httpShouldSetCookies=false
        config.urlCredentialStorage=nil
        config.timeoutIntervalForRequest=3
        config.timeoutIntervalForResource=5
        let session=URLSession(configuration:config,delegate:self,delegateQueue:nil)
        var request=URLRequest(url:url)
        request.setValue("image/jpeg, image/png",forHTTPHeaderField:"Accept")
        request.setValue("identity",forHTTPHeaderField:"Accept-Encoding")
        session.dataTask(with:request).resume()
    }
    func urlSession(_ session:URLSession,task:URLSessionTask,willPerformHTTPRedirection response:HTTPURLResponse,
                    newRequest request:URLRequest,completionHandler:@escaping (URLRequest?)->Void) {
        completionHandler(nil)
    }
    func accepts(_ response:URLResponse)->Bool {
        guard let http=response as? HTTPURLResponse else {return false}
        return http.url==url && http.statusCode==200 && http.expectedContentLength<=Int64(byteLimit)
             && ["image/jpeg","image/png"].contains(http.mimeType ?? "")
    }
    func urlSession(_ session:URLSession,dataTask:URLSessionDataTask,didReceive response:URLResponse,
                    completionHandler:@escaping (URLSession.ResponseDisposition)->Void) {
        completionHandler(accepts(response) ? .allow:.cancel)
    }
    func urlSession(_ session:URLSession,dataTask:URLSessionDataTask,didReceive chunk:Data) {
        guard chunk.count<=byteLimit-data.count else {dataTask.cancel();return}
        data.append(chunk)
    }
    func urlSession(_ session:URLSession,task:URLSessionTask,didCompleteWithError error:Error?) {
        session.finishTasksAndInvalidate()
        done(error==nil ? thumbnail(data):nil)
    }
}
func empty(_ status:String,front:Bool=false)->String {
    let line=status+"\t-\t-\t-\t-\t-\t-"
    return status=="ok" ? line+"\t-\tpaused\t"+(front ? "front":"background") : line
}
func spotifyIsFront(_ app:NSRunningApplication)->Bool {
    app.bundleIdentifier==bundleID && !app.isTerminated &&
        NSWorkspace.shared.frontmostApplication?.processIdentifier==app.processIdentifier
}
extension Player {
    func flag(_ key:Field) throws -> Bool {
        guard let value=try get(key).coerce(toDescriptorType:code("bool")) else {throw Problem.unavailable}
        return value.booleanValue
    }
    func number(_ key:Field) throws -> Int32 {
        guard let value=try get(key).coerce(toDescriptorType:code("long")) else {throw Problem.unavailable}
        return value.int32Value
    }
    func toggleLabel(_ key:Field)->String {
        guard let state=try? flag(key) else {return "-"}
        return state ? "on":"off"
    }
    func uri()->String? {
        guard let raw=try? get(.trackID).stringValue else{return nil}
        let id=raw.hasPrefix("spotify:track:") ? String(raw.dropFirst(14)) : raw
        guard id.utf8.count==22,id.allSatisfy({$0.isASCII && ($0.isLetter || $0.isNumber)}) else{return nil}
        return "spotify:track:"+id
    }
    func report(front:Bool) -> String {
        let before=uri()
        // Some playback devices don't expose a volume. Still show the track and its cover.
        let volume=(try? number(.volume)) ?? -1
        let art=artKey(try? get(.artwork).stringValue)
        let title=try? get(.title).stringValue
        let artist=try? get(.artist).stringValue
        let playing=(try? get(.playback).enumCodeValue)==code("kPSP")
        var progress="-"
        if playing,
           let duration=try? number(.duration), duration>0,
           let pos=try? get(.position).coerce(toDescriptorType:code("doub"))?.doubleValue,
           pos.isFinite,pos>=0 {
            progress=String(Int(min(1000,pos*1000000/Double(duration))))
        }
        let unchanged=art != nil && title != nil && artKey(try? get(.artwork).stringValue)==art
        let modes=(try? flag(.enabled))==true
        let row=["ok",field(title,limit:256),field(artist),(0...100).contains(volume) ? String(volume):"-",
                modes ? toggleLabel(.shuffle):"-",modes ? toggleLabel(.loop):"-",unchanged ? (art ?? "-"):"-",
                progress,playing ? "playing":"paused",front ? "front":"background"]
        let fields=before != nil && before==uri() ? row+[before!] : row
        return fields.joined(separator:"\t")
    }
    func perform(_ command:Command, restore:Int32=10) throws {
        switch command {
        case .status: return
        case .open,.back: throw Problem.unavailable
        case .toggle: try skip(.toggle)
        case .previous: try skip(.previous)
        case .next: try skip(.next)
        case .louder,.quieter,.mute,.unmute:
            let current=try number(.volume)
            guard (0...100).contains(current) else {throw Problem.unavailable}
            let target:Int32
            switch command {
            case .louder: target=min(100,current+10)
            case .quieter: target=max(0,current-10)
            case .mute: target=0
            case .unmute:
                guard current==0,(1...100).contains(restore) else {return}
                target=restore
            default: throw Problem.unavailable
            }
            guard target != current else {return}
            try set(.volume,Desc(int32:target))
        case .rewind,.forward:
            let duration=try number(.duration) // Spotify reports duration in milliseconds.
            guard duration>0,let pos=try get(.position).coerce(toDescriptorType:code("doub"))?.doubleValue,
                  pos.isFinite,pos>=0 else {throw Problem.unavailable}
            let last=max(0,Double(duration)/1000-0.1)
            let target=min(last,max(0,pos+(command == .forward ? 15 : -15)))
            if target != pos {try set(.position,Desc(double:target))}
        case .shuffle,.repeat:
            guard try flag(.enabled) else {throw Problem.unavailable}
            let key:Field=command == .shuffle ? .shuffle:.loop
            let next=try !flag(key)
            try set(key,Desc(boolean:next))
        }
    }
}

#if TEST
final class Fake:Player {
    var props:[Field:Desc]=[.volume:Desc(int32:98),.title:Desc(string:"Track\n\tA"),.artist:Desc(string:"X\u{0d}Y"),
        .position:Desc(double:10.5),.duration:Desc(int32:40000),.enabled:Desc(boolean:true),
        .shuffle:Desc(boolean:false),.loop:Desc(boolean:true)]
    var writes=0
    var steps=[TrackStep]()
    func skip(_ step:TrackStep){ steps.append(step) }
    func get(_ key:Field)throws -> Desc {guard let value=props[key] else {throw Problem.unavailable};return value}
    func set(_ key:Field,_ value:Desc) {props[key]=value;writes += 1}
}
func fixtures() throws {
    precondition(Field.title.descriptor.forKeyword(code("from"))?.forKeyword(code("seld"))?.typeCodeValue==code("pTrk"))
    let fake=Fake()
    try fake.perform(.status)
    let line=fake.report(front:false)
    precondition(line=="ok\tTrack A\tX Y\t98\toff\ton\t-\t-\tpaused\tbackground" && fake.writes==0 && fake.steps.isEmpty)
    fake.props[.trackID]=Desc(string:"spotify:track:7a3LWj5xSFhFRYmztS8wgK")
    precondition(fake.report(front:false).hasSuffix("\tspotify:track:7a3LWj5xSFhFRYmztS8wgK"))
    fake.props[.trackID]=Desc(string:"spotify:episode:7a3LWj5xSFhFRYmztS8wgK")
    precondition(fake.uri()==nil)
    fake.props[.trackID]=nil
    try fake.perform(.previous)
    try fake.perform(.next)
    try fake.perform(.toggle)
    precondition(fake.steps==[.previous,.next,.toggle] && fake.writes==0)
    let events=fake.steps.map{$0.event(for:Desc(processIdentifier:getpid()))}
    precondition(events.allSatisfy{$0.eventClass==code("spfy")} && events.map{$0.eventID}==[code("Prev"),code("Next"),code("PlPs")])
    let key=String(repeating:"a0",count:20)
    let raw=artPrefix+key
    fake.props[.artwork]=Desc(string:raw)
    let withCover=fake.report(front:false)
    precondition(withCover.hasSuffix("\t"+key+"\t-\tpaused\tbackground"))
    fake.props[.playback]=Desc(enumCode:code("kPSP"))
    precondition(fake.report(front:true).hasSuffix("\t"+key+"\t262\tplaying\tfront"))
    fake.props[.artwork]=nil
    precondition(fake.report(front:false).hasSuffix("\t-\t262\tplaying\tbackground"))
    fake.props[.artwork]=Desc(string:raw)
    fake.props[.playback]=Desc(enumCode:code("kPSp"))
    precondition(fake.report(front:false)==withCover)
    fake.props[.volume]=nil
    precondition(fake.report(front:false)=="ok\tTrack A\tX Y\t-\toff\ton\t"+key+"\t-\tpaused\tbackground")
    fake.props[.volume]=Desc(int32:98)
    for bad in [raw+"?token",raw+"#anchor",raw+"/",raw+"%",artPrefix+"../"+key,artPrefix+key+key,
                "http://i.scdn.co/image/"+key,"https://i.scdn.co.evil/image/"+key,"https://user@i.scdn.co/image/"+key] {
        precondition(artKey(bad)==nil)
    }
    let url=URL(string:raw)!
    let download=ArtworkDownload(url){_ in fatalError("fixture must not request the network")}
    func response(_ status:Int,_ mime:String,_ size:Int)->HTTPURLResponse {
        HTTPURLResponse(url:url,statusCode:status,httpVersion:"HTTP/1.1",
                        headerFields:["Content-Type":mime,"Content-Length":String(size)])!
    }
    precondition(download.accepts(response(200,"image/jpeg",20000)))
    precondition(!download.accepts(response(302,"image/jpeg",20000)))
    precondition(!download.accepts(response(200,"text/html",20000)))
    precondition(!download.accepts(response(200,"image/png",byteLimit+1)))
    func fixture(_ width:Int)->Data {
        let ctx=CGContext(data:nil,width:width,height:384,bitsPerComponent:8,bytesPerRow:0,
                          space:CGColorSpaceCreateDeviceRGB(),bitmapInfo:CGImageAlphaInfo.noneSkipLast.rawValue)!
        let bytes=NSMutableData()
        let dst=CGImageDestinationCreateWithData(bytes,UTType.jpeg.identifier as CFString,1,nil)!
        CGImageDestinationAddImage(dst,ctx.makeImage()!,nil)
        precondition(CGImageDestinationFinalize(dst))
        return bytes as Data
    }
    precondition(thumbnail(Data([1,2,3]))==nil && thumbnail(fixture(2049))==nil)
    precondition(thumbnail(Data(count:byteLimit+1))==nil)
    let scaled=thumbnail(fixture(512))!
    let decoded=CGImageSourceCreateImageAtIndex(CGImageSourceCreateWithData(scaled as CFData,nil)!,0,nil)!
    precondition(decoded.width==432 && decoded.height==432 && scaled.count<=1024*1024)
    for (op,target) in [(Command.louder,100),(.louder,100),(.quieter,90),(.mute,0),(.quieter,0),(.unmute,90),(.quieter,80),(.unmute,80)] {
        try fake.perform(op,restore:90)
        precondition(fake.props[.volume]?.int32Value==Int32(target))
    }
    fake.props[.volume]=Desc(int32:5)
    try fake.perform(.quieter)
    try fake.perform(.unmute,restore:101)
    precondition(fake.props[.volume]?.int32Value==0)
    let beforeInvalid = fake.writes
    for invalid:Int32 in [-1,101] {
        fake.props[.volume]=Desc(int32:invalid)
        do {try fake.perform(.louder);fatalError("invalid volume")} catch Problem.unavailable {}
    }
    precondition(fake.writes==beforeInvalid)
    try fake.perform(.rewind);precondition(fake.props[.position]?.doubleValue==0)
    try fake.perform(.forward);precondition(fake.props[.position]?.doubleValue==15)
    try fake.perform(.forward);try fake.perform(.forward);precondition(fake.props[.position]?.doubleValue==39.9)
    try fake.perform(.shuffle);try fake.perform(.repeat)
    precondition(fake.toggleLabel(.shuffle)=="on" && fake.toggleLabel(.loop)=="off")
    let count=fake.writes
    fake.props[.enabled]=Desc(boolean:false)
    precondition(fake.report(front:false).split(separator:"\t")[4...5].allSatisfy{$0=="-"} )
    do {try fake.perform(.shuffle);fatalError("disabled shuffle")} catch Problem.unavailable {}
    fake.props[.enabled]=nil
    do {try fake.perform(.repeat);fatalError("unknown permission")} catch Problem.unavailable {}
    precondition(count==fake.writes && field(String(repeating:"x",count:123)).count==40)
    precondition(field(nil)=="-" && field("\t\n")=="-" && empty("access").split(separator:"\t").count==7)
    fake.props[.title]=Desc(string:String(repeating:"♫",count:270))
    let longTitle=fake.report(front:true).split(separator:"\t")
    precondition(longTitle.count==10 && longTitle[1].count==256)
    precondition(empty("ok").split(separator:"\t").count==10)
    print("PASS: Spotify previous/next/playpause events, front and background, playback without artwork, artwork with and without volume, 432px thumbnail, property descriptors, TSV sanitization, read-only status, volume steps, mute, restore and bounds, seek bounds, shuffle/repeat availability")
}
try fixtures()
#else
let args=Array(CommandLine.arguments.dropFirst())
if args==["artwork"] {
    guard let key=readLine(),artKey(artPrefix+key)==key,let url=URL(string:artPrefix+key) else {exit(2)}
    ArtworkDownload(url){ png in
        guard let png else {exit(1)}
        FileHandle.standardOutput.write(png)
        exit(0)
    }.start()
    dispatchMain()
}
let request=args==["status","--request-access"]
let restore = args.count==2 && args[0]=="unmute" ? Int32(args[1]) : nil
guard (args.count==1 || request || restore != nil),let command=Command(rawValue:args[0]) else {print(empty("failed"));exit(2)}
if command == .open {
    let ws=NSWorkspace.shared
    guard let url=ws.urlForApplication(withBundleIdentifier:bundleID) else {print(empty("failed"));exit(0)}
    ws.openApplication(at:url,configuration:.init()) { app,error in
        print(empty(error==nil ? "ok":"failed",front:app.map(spotifyIsFront) ?? false))
        exit(0)
    }
    RunLoop.current.run(until:Date(timeIntervalSinceNow:8))
    print(empty("failed"));exit(0)
}
guard let app=NSRunningApplication.runningApplications(withBundleIdentifier:bundleID).first else {
    print(empty("closed"));exit(0)
}
if command == .back {
    // A stale keypad press after switching apps must never hide the new foreground app.
    guard spotifyIsFront(app) else {print(empty("ok"));exit(0)}
    print(empty(app.hide() ? "ok":"failed"))
    exit(0)
}
DispatchQueue.global(qos:.userInitiated).async {
    do {
        let player=try Spotify(app,request:request)
        do {try player.perform(command,restore:restore ?? 10)}
        catch where command == .shuffle || command == .repeat {
            // Playback context may have changed since the key was drawn.
            var fields=player.report(front:spotifyIsFront(app)).components(separatedBy:"\t")
            fields[4]="-"; fields[5]="-"
            print(fields.joined(separator:"\t"));exit(0)
        }
        print(player.report(front:spotifyIsFront(app)))
    } catch Problem.access {print(empty("access"))}
      catch {print(empty("failed"))}
    exit(0)
}
dispatchMain()
#endif
