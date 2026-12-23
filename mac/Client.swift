import Foundation

@main
enum Client {
    static func main() {
        guard CommandLine.arguments.count==2, let command=MXCommand(rawValue:CommandLine.arguments[1]) else {
            print("missing\tclosed\t-\t-\t-\t-")
            return
        }
        print(MXTransport.user.request(command))
    }
}
