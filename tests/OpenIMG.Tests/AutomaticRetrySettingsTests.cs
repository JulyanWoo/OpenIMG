using System.IO;
using OpenIMG.Application.Configuration;
using OpenIMG.Infrastructure.Configuration;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Unit)]
public sealed class AutomaticRetrySettingsTests
{
    [Fact]
    public void AutomaticRetryIsOptInAndSurvivesSettingsReload()
    {
        var workspace = TestArtifactWorkspace.Create("automatic-retry-settings");
        var path = Path.Combine(workspace, "settings.json");
        try
        {
            var options = new OpenImgOptions();
            Assert.False(options.AutomaticRetryEnabled);
            options.AutomaticRetryEnabled = true;
            SettingsService.SaveSettings(options, path);
            Assert.True(SettingsService.LoadOrCreateSettings(path).AutomaticRetryEnabled);
            options.AutomaticRetryEnabled = false;
            SettingsService.SaveSettings(options, path);
            Assert.False(SettingsService.LoadOrCreateSettings(path).AutomaticRetryEnabled);
        }
        finally { Directory.Delete(workspace, true); }
    }
}
