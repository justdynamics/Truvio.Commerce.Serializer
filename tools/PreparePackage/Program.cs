using System.Globalization;
using System.Text.Json;
using Truvio.Commerce.Serializer.Serialization;

const string usage = "PreparePackage --root <dir containing _content> --area-id <target ID> " +
    "--select <_content/.../paragraph-*.yml> [--select <another>] --out <new directory> " +
    "[--operation update|delete --baseline <prior reviewed content root>]";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

try
{
    string? root = null, output = null, operation = null, baseline = null;
    int? area = null;
    var selection = new List<string>();
    for (int i = 0; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            throw new ArgumentException(usage);
        var value = args[i + 1];
        switch (args[i])
        {
            case "--root" when root is null: root = value; break;
            case "--area-id" when area is null && int.TryParse(value, out var id): area = id; break;
            case "--out" when output is null: output = value; break;
            case "--operation" when operation is null: operation = value; break;
            case "--baseline" when baseline is null: baseline = value; break;
            case "--select": selection.Add(value); break;
            default: throw new ArgumentException(usage);
        }
    }
    if (root is null || area is not > 0 || output is null || selection.Count == 0)
        throw new ArgumentException(usage);

    var epoch = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
    DateTimeOffset? stamp = epoch is null ? null :
        DateTimeOffset.FromUnixTimeSeconds(long.Parse(epoch, CultureInfo.InvariantCulture));
    var package = PreparePackage.Build(root, area.Value, selection, output, operation ?? "create", baseline, stamp);
    Console.WriteLine(JsonSerializer.Serialize(package, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"PreparePackage failed. {e.Message}");
    return 1;
}
