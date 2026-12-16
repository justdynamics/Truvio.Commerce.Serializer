using Truvio.Commerce.Serializer.AdminUI.Models;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.AdminUI;

public class PartnerReleaseGuideTests
{
    [Fact]
    public void GuideIsAvailableBeforeConfigurationAndNamesTheExistingPreviewAction()
    {
        var guide = new SerializerSettingsModel { NeedsSetup = true }.PartnerReleaseGuide;
        Assert.Contains("Git", guide);
        Assert.Contains("PreparePackage", guide);
        Assert.Contains("Preview deserialize (Merge)", guide);
        Assert.Contains("approval", guide);
    }
}
