using Microsoft.Diagnostics.Tracing.Session;
using System;
using System.Runtime.InteropServices;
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
    /// A Windows test that is skipped when the given provider is not registered on the machine.
    /// </summary>
    public class RegisteredProviderFactAttribute : WindowsFactAttribute
    {
        public RegisteredProviderFactAttribute(string providerName)
        {
            if (Skip == null && TraceEventProviders.GetProviderGuidByName(providerName) == Guid.Empty)
            {
                Skip = $"Test requires the {providerName} provider, which is not registered";
            }
        }
    }
}
