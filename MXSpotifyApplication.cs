[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
[assembly: System.Reflection.AssemblyVersion("1.9.6.0")]

namespace Loupedeck.MXSpotifyPlugin
{
    using System;


    public class MXSpotifyApplication : ClientApplication
    {
        public MXSpotifyApplication()
        {
        }

        protected override String GetProcessName() => "";

        protected override String GetBundleName() => "";

        public override ClientApplicationStatus GetApplicationStatus() => ClientApplicationStatus.Unknown;
    }
}
