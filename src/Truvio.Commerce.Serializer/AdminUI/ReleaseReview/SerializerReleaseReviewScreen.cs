using System.Net;
using System.Text.Encodings.Web;
using Dynamicweb.Application.UI;
using Dynamicweb.CoreUI.Displays.Information;
using Dynamicweb.CoreUI.Layout;
using Dynamicweb.CoreUI.Navigation;
using Dynamicweb.CoreUI.Screens;
using Truvio.Commerce.Serializer.AdminUI.Queries;
using Truvio.Commerce.Serializer.AdminUI.Tree;

namespace Truvio.Commerce.Serializer.AdminUI.Screens;

public sealed class SerializerReleaseReviewScreen : OverviewScreenBase<SerializerReleaseReviewModel>
{
    protected override string GetScreenName() => "Release review";

    protected override void BuildOverviewScreen()
    {
        if (Model == null) return;
        AddComponent(new HtmlBlock { Value = Frame(Model), DisableValidation = true },
            "Review a feature", Group.GroupWidth.Col_12);
    }

    internal static string Frame(SerializerReleaseReviewModel model)
    {
        using var input = typeof(SerializerReleaseReviewScreen).Assembly.GetManifestResourceStream("Serializer.Review.html")
            ?? throw new InvalidOperationException("Missing embedded release review.");
        using var reader = new StreamReader(input);
        // Dynamicweb renders the block in admin. Keep snapshots in a network-isolated frame.
        // Escape JSON as a JS string separately from HTML attribute encoding.
        var document = reader.ReadToEnd()
            .Replace("__NOTICE__", JavaScriptEncoder.Default.Encode(model.Notice))
            .Replace("__SNAPSHOTS__", JavaScriptEncoder.Default.Encode(model.Payload));
        return "<iframe title=\"Serializer release review\" sandbox=\"allow-scripts allow-downloads\" " +
               "referrerpolicy=\"no-referrer\" style=\"width:100%;height:76vh;min-height:540px;border:0;display:block\" srcdoc=\"" +
               WebUtility.HtmlEncode(document) + "\"></iframe>";
    }
}

public sealed class SerializerReleaseReviewNavigation : NavigationNodePathProvider<SerializerReleaseReviewModel>
{
    public SerializerReleaseReviewNavigation() => AllowNullModel = true;
    protected override NavigationNodePath GetNavigationNodePathInternal(SerializerReleaseReviewModel? model) =>
        new([
            typeof(SettingsArea).FullName,
            NavigationContext.Empty,
            typeof(SystemSection).FullName,
            SerializerSettingsNodeProvider.DeveloperRootId,
            SerializerSettingsNodeProvider.SerializeNodeId,
            SerializerSettingsNodeProvider.ReleaseReviewNodeId
        ]);
}
