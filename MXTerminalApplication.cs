[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
[assembly: System.Reflection.AssemblyVersion("1.5.0.0")]

namespace Loupedeck.MXTerminalPlugin
{
    using System;


    public class MXTerminalApplication : ClientApplication
    {
        public MXTerminalApplication()
        {
        }

        protected override String GetProcessName() => "";

        protected override String GetBundleName() => "";

        public override ClientApplicationStatus GetApplicationStatus() => ClientApplicationStatus.Unknown;
    }
}
