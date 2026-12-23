[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
[assembly: System.Reflection.AssemblyVersion("1.10.0.0")]

namespace Loupedeck.MXAgentsPlugin
{
    using System;


    public class MXAgentsApplication : ClientApplication
    {
        public MXAgentsApplication()
        {
        }

        protected override String GetProcessName() => "";

        protected override String GetBundleName() => "";

        public override ClientApplicationStatus GetApplicationStatus() => ClientApplicationStatus.Unknown;
    }
}
