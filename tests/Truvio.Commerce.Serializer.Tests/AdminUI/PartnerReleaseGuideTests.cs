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

    [Fact]
    public void GuideCannotBeSavedAsAnEditableSettingAndExplainsGuardedChanges()
    {
        var property = typeof(SerializerSettingsModel).GetProperty(nameof(SerializerSettingsModel.PartnerReleaseGuide));
        Assert.NotNull(property);
        Assert.False(property.CanWrite);
        var guide = new SerializerSettingsModel().PartnerReleaseGuide;
        Assert.Equal(4, guide.Split('\n').Length);
        Assert.Contains("Updates and deletions require a reviewed baseline", guide);
        Assert.Contains("Stop on editor conflicts", guide);
    }
}
