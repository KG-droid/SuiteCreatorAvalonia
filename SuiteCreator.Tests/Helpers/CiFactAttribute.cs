namespace SuiteCreator.Tests.Helpers;

/// <summary>For tests that change the machine they run on (e.g. trust a certificate), so belong on GitHub's throwaway runner.</summary>
public sealed class CiFactAttribute : FactAttribute
{
    public CiFactAttribute()
    {
        if (System.Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Skip = "Changes the machine it runs on, so it only runs on GitHub Actions.";
    }
}
