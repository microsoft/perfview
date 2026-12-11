using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Symbols.Authentication;
using Xunit;

namespace SymbolsAuthTests
{
    public class TargetFrameworkTests
    {
        [Fact]
        public void ProjectReferenceSelectsCompatibleSymbolsAuth()
        {
#if NET462
            const string expected = ".NETStandard,Version=v2.0";
#else
            const string expected = ".NETCoreApp,Version=v8.0";
#endif
            Assert.Equal(expected, typeof(AuthToken).Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName);
        }
    }
}
