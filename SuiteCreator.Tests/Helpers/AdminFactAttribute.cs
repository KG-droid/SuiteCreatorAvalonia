using System.Security.Principal;

namespace SuiteCreator.Tests.Helpers;

public sealed class AdminFactAttribute : FactAttribute
{
    public AdminFactAttribute()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Needs an elevated (Run as administrator) test run.";
    }
}
