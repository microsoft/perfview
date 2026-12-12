using System;
using System.Reflection;
using System.Runtime.Versioning;
using Xunit;

namespace FastSerializationTests
{
    public class TargetFrameworkTests
    {
        [Fact]
        public void ProjectReferencesSelectCompatibleLibraries()
        {
#if NET462
            const string expected = ".NETStandard,Version=v2.0";
#else
            const string expected = ".NETCoreApp,Version=v8.0";
#endif
            Assert.Equal(expected, FrameworkOf(typeof(FastSerialization.Serializer)));
            Assert.Equal(expected, FrameworkOf(typeof(Graphs.MemoryGraph)));
        }

        private static string FrameworkOf(Type type) =>
            type.Assembly.GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName;
    }
}
