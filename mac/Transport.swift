import Foundation
import Darwin

// Requests and replies are one short UTF-8 line over a local, same-user stream.
// There is no generic command execution, network listener or automation API.
enum MXCommand: String, CaseIterable {
    case status, off, ambient, adaptive, anc, down, up, auto, connect
}

struct MXTransport {
    let directory: String
    var path: String { directory + "/control.sock" }
    static let user = MXTransport(directory: FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Application Support/BudsyMX").path)
    static let unavailable = "failed\tclosed\t-\t-\t-\t-"

    private func owned(_ path: String, _ kind: mode_t, _ permissions: mode_t) -> Bool {
        var s = stat()
        return lstat(path, &s) == 0 && (s.st_mode & S_IFMT) == kind &&
            s.st_uid == geteuid() && (s.st_mode & 0o777) == permissions
    }

    private func address(_ body: (UnsafePointer<sockaddr>, socklen_t) -> Int32) -> Bool {
        var addr = sockaddr_un()
        let bytes = Array(path.utf8) + [0]
        guard bytes.count <= MemoryLayout.size(ofValue: addr.sun_path) else { return false }
        addr.sun_family = sa_family_t(AF_UNIX)
        addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
        withUnsafeMutableBytes(of: &addr.sun_path) { $0.copyBytes(from: bytes) }
        let len = socklen_t(addr.sun_len)
        return withUnsafePointer(to: &addr) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { body($0, len) == 0 }
        }
    }

    private func prepare(_ fd: Int32) -> Bool {
        var yes:Int32 = 1
        var tv = timeval(tv_sec: 1, tv_usec: 0)
        let len = socklen_t(MemoryLayout<timeval>.size)
        return fcntl(fd, F_SETFD, FD_CLOEXEC) == 0 &&
            setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size)) == 0 &&
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, len) == 0 &&
            setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, len) == 0
    }

    private func trusted(_ fd: Int32) -> Bool {
        var uid: uid_t = 0
        var gid: gid_t = 0
        return getpeereid(fd, &uid, &gid) == 0 && uid == geteuid()
    }

    private func sendLine(_ line:String, _ fd:Int32) -> Bool {
        let bytes = Array((line + "\n").utf8)
        return bytes.withUnsafeBytes { send(fd, $0.baseAddress, $0.count, 0) == $0.count }
    }

    private func readLine(_ fd:Int32, limit:Int) -> String? {
        var bytes:[UInt8] = []
        var chunk=[UInt8](repeating:0,count:limit)
        let end = DispatchTime.now().uptimeNanoseconds + 1_000_000_000
        while bytes.count < limit && DispatchTime.now().uptimeNanoseconds < end {
            let n = recv(fd, &chunk, limit - bytes.count, 0)
            guard n > 0 else { return nil }
            bytes += chunk.prefix(n)
            if bytes.last == 10 { return String(bytes:bytes.dropLast(),encoding:.utf8) }
        }
        return nil
    }

    func request(_ command:MXCommand) -> String {
        guard owned(directory,S_IFDIR,0o700), owned(path,S_IFSOCK,0o600) else { return Self.unavailable }
        let fd=socket(AF_UNIX,SOCK_STREAM,0)
        guard fd >= 0 else { return Self.unavailable }
        defer { close(fd) }
        guard prepare(fd), address({ Darwin.connect(fd,$0,$1) }), trusted(fd),
              sendLine(command.rawValue,fd), let line=readLine(fd,limit:96),
              line.split(separator:"\t").count==6, !line.contains("\n") else { return Self.unavailable }
        return line
    }

    func start(_ handle:@escaping @Sendable (MXCommand) -> String) -> Bool {
        guard mkdir(directory,0o700)==0 || errno==EEXIST, owned(directory,S_IFDIR,0o700) else { return false }
        var info=stat()
        if lstat(path,&info)==0 {
            // Only replace our own, stale Unix socket. Never unlink regular files or links.
            guard owned(path,S_IFSOCK,0o600) else { return false }
            let probe=socket(AF_UNIX,SOCK_STREAM,0)
            guard probe >= 0 else { return false }
            let inactive = prepare(probe) && !address({ Darwin.connect(probe,$0,$1) }) && errno==ECONNREFUSED
            close(probe)
            guard inactive, unlink(path)==0 else {return false}
        }
        let listener=socket(AF_UNIX,SOCK_STREAM,0)
        guard listener >= 0 else { return false }
        guard prepare(listener), address({ Darwin.bind(listener,$0,$1) }), chmod(path,0o600)==0,
              owned(path,S_IFSOCK,0o600), listen(listener,8)==0 else { close(listener);return false }
        DispatchQueue(label:"local.mxkeypad.BudsyMX.control",qos:.userInitiated).async {
            defer {close(listener)}
            while true {
                let fd=accept(listener,nil,nil)
                if fd < 0 {
                    if errno==EINTR || errno==ECONNABORTED {continue}
                    return
                }
                defer {close(fd)}
                guard trusted(fd), prepare(fd), let line=readLine(fd,limit:16),
                      let command=MXCommand(rawValue:line) else {continue}
                _=sendLine(handle(command),fd)
            }
        }
        return true
    }
}
