using SuiteCreatorAvalonia.Models.Package;

namespace SuiteCreator.Tests;

public class OtherRemovalPkgTests
{
    [Fact]
    public void Clone_and_UpdateFrom_keep_the_restart_countdown()
    {
        OtherRemovalPkg source = new() { Name = "Removal", RestartCountdown = 300 };
        OtherRemovalPkg target = new();

        target.UpdateFrom(source);

        Assert.Equal(300, source.Clone().RestartCountdown);
        Assert.Equal(300, target.RestartCountdown);
    }
}
