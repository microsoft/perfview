using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Tracing;
using Xunit;

namespace TraceEventTests
{
    public class TargetFrameworkTests
    {
        [Fact]
        public void ProjectReferenceSelectsCompatibleTraceEvent()
        {
#if NET462
            const string expected = ".NETStandard,Version=v2.0";
#else
            const string expected = ".NETCoreApp,Version=v8.0";
#endif
            Assert.Equal(expected, typeof(TraceEvent).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName);
        }
    }
}
