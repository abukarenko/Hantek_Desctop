using HantekUsb;
using System.Text.Json;

if (args.Length is < 1 or > 2 || args.Length == 2 && args[1] is not ("--check-timebase" or "--check-vertical")) throw new ArgumentException("Usage: HardwareProbe output-directory [--check-timebase|--check-vertical]. Default: read-only.");
Directory.CreateDirectory(args[0]);
var journal = new List<string>();
var result = new Dictionary<string, object?> { ["Time"] = DateTimeOffset.Now };
try
{
    var devices = Devices.Find(); result["Devices"] = devices;
    if (devices.Count != 1) throw new IOException("Expected exactly one 049F:505A device.");
    using var scope = new Scope(new WinUsbTransport(devices.Single()));
    scope.Log = line => { journal.Add(line); Console.WriteLine(line); };
    scope.Sync(); result["Echo"] = "confirmed";
    var settings = scope.ReadSettings(); result["Settings"] = settings.Values;
    result["SettingsHex"] = Convert.ToHexString(settings.Raw);
    foreach (int channel in new[] {1,2})
    {
        byte[] raw = scope.ReadChannel(channel);
        result[$"CH{channel}Count"] = raw.Length;
        File.WriteAllBytes(Path.Combine(args[0], $"CH{channel}.int8.bin"), raw);
        File.WriteAllLines(Path.Combine(args[0], $"CH{channel}-raw.csv"), new[] { "index,raw_int8" }.Concat(raw.Select((b,i) => $"{i},{unchecked((sbyte)b)}")));
        Console.WriteLine($"CH{channel}: {raw.Length} samples");
    }
    if (args.Length == 2 && args[1]=="--check-timebase")
    {
        long before = scope.ReadSettings()["HORIZ-TB"];
        byte key = before > 0 ? (byte)40 : (byte)41;
        long expected = before > 0 ? before - 1 : before + 1;
        result["TimebaseBefore"] = before;
        try
        {
            scope.PressKey(key);
            var changed = scope.ReadSettings();
            result["TimebaseAfterStep"] = changed["HORIZ-TB"];
            if (changed["HORIZ-TB"] != expected) throw new IOException("Timebase step did not produce the expected read-back.");
        }
        finally
        {
            long current = scope.ReadSettings()["HORIZ-TB"];
            if (current == expected) scope.PressKey(key == 40 ? (byte)41 : (byte)40);
            long restored = scope.ReadSettings()["HORIZ-TB"];
            result["TimebaseRestored"] = restored;
            if (restored != before) throw new IOException("Timebase was not restored; inspect the instrument.");
        }
    }
    if(args.Length==2 && args[1]=="--check-vertical")
    {
        string field="VERT-CH1-20MHZ";
        long original=scope.ReadSettings()[field];
        result["VerticalField"]=field;result["VerticalBefore"]=original;
        try
        {
            var changed=scope.SetVertical(new Dictionary<string,long>{{field,original==0?1:0}});
            result["VerticalAfterStep"]=changed[field];
        }
        finally
        {
            var restored=scope.SetVertical(new Dictionary<string,long>{{field,original}});
            result["VerticalRestored"]=restored[field];
            if(restored[field]!=original)throw new IOException("Vertical setting was not restored.");
        }
    }
    result["Result"] = "completed";
}
catch (Exception ex)
{
    result["Error"] = ex.ToString(); Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1;
}
finally
{
    result["Log"] = journal;
    File.WriteAllText(Path.Combine(args[0], "probe.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions {WriteIndented=true}));
}
