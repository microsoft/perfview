using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Utilities;
using Xunit;

namespace TraceEventTests
{
    public class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Skip = "Test requires Windows platform";
            }
        }
    }

    /// <summary>
    /// A test that needs Windows build 'minimumBuild' or later.
    /// </summary>
    public class WindowsBuildFactAttribute : WindowsFactAttribute
    {
        public WindowsBuildFactAttribute(int minimumBuild)
        {
            if (Skip == null && OperatingSystemVersion.BuildNumber < minimumBuild)
            {
                Skip = $"Test requires Windows build {minimumBuild} or later";
            }
        }
    }
}
