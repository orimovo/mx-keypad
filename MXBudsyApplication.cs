[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
[assembly: System.Reflection.AssemblyVersion("1.5.1.0")]

namespace Loupedeck.MXBudsyPlugin
{
    using System;


    public class MXBudsyApplication : ClientApplication
    {
        public MXBudsyApplication()
        {
        }

        protected override String GetProcessName() => "";

        protected override String GetBundleName() => "";

        public override ClientApplicationStatus GetApplicationStatus() => ClientApplicationStatus.Unknown;
    }
}
