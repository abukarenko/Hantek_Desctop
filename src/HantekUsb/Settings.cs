using System.Reflection;
using System.Text.RegularExpressions;
using System.Buffers.Binary;

namespace HantekUsb;

public sealed class Settings
{
    public byte[] Raw { get; }
    public Dictionary<string, long> Values { get; } = [];
    readonly Dictionary<string, (int Offset, int Size)> layout = [];
    public Settings(byte[] raw)
    {
        if (raw.Length != 208) throw new IOException($"Получено {raw.Length} байт настроек вместо 208. Эта прошивка не поддержана; управление отключено.");
        Raw = raw.ToArray();
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("HantekUsb.protocol.inf")!;
        using var reader = new StreamReader(stream);
        int offset = 0; bool started = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("[START]")) { started = true; continue; }
            if (line.StartsWith("[END]")) break;
            var match = Regex.Match(line, @"^\[([^\]]+)\]\s+(\d+)");
            if (!started || !match.Success) continue;
            int n = int.Parse(match.Groups[2].Value);
            layout[match.Groups[1].Value] = (offset,n);
            Values[match.Groups[1].Value] = n switch {
                1 => raw[offset], 2 => BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(offset)),
                8 => BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(offset)), _ => throw new IOException("Неверная схема настроек.") };
            offset += n;
        }
        if (offset != 208) throw new IOException("Неверная схема настроек.");
    }
    public long this[string name] => Values[name];
    public byte[] EncodeVertical(IReadOnlyDictionary<string, long> changes)
    {
        byte[] raw = Raw.ToArray();
        foreach (var (name,value) in changes)
        {
            bool allowed = Regex.IsMatch(name, @"^VERT-CH[12]-(DISP|VB|COUP|20MHZ)$");
            long max = name.EndsWith("-VB") ? 12 : name.EndsWith("-COUP") ? 2 : 1;
            long min = name.EndsWith("-VB") ? 1 : 0;
            if (!allowed || value < min || value > max) throw new ArgumentException("Поле или значение не входит в проверенный список: " + name);
            raw[layout[name].Offset] = checked((byte)value);
        }
        return raw;
    }
    public static int VoltageIndex(double effectiveVdiv, long probe)
    {
        if (probe is < 0 or > 3) throw new IOException("Неизвестное ослабление щупа.");
        double input = effectiveVdiv / Math.Pow(10, probe);
        if(input < Voltage[1]*.999999) throw new IOException("Запрошенный масштаб недоступен с текущим ослаблением щупа.");
        for (int i = 1; i < Voltage.Length; i++) if (Voltage[i] >= input * .999999) return i;
        throw new IOException("Для текущего щупа масштаб недоступен.");
    }
    static readonly double[] Voltage = [.001,.002,.005,.01,.02,.05,.1,.2,.5,1,2,5,10];
    public double VoltsPerDiv(int ch)
    {
        long vb = this[$"VERT-CH{ch}-VB"], probe = this[$"VERT-CH{ch}-PROBE"];
        if (vb < 0 || vb >= Voltage.Length || probe < 0 || probe > 3) throw new IOException("Неизвестный масштаб канала.");
        if (this[$"VERT-CH{ch}-FINE"] != 0 || this[$"VERT-CH{ch}-RPHASE"] != 0)
            throw new IOException("Физическая шкала для плавного усиления/инверсии не проверена. Используйте исходные отсчёты.");
        return Voltage[vb] * Math.Pow(10, probe);
    }
    public double SecondsPerDiv()
    {
        long tb = this["HORIZ-TB"];
        if (tb < 0 || tb > 31 || this["HORIZ-WIN-STATE"] != 0) throw new IOException("Неизвестная или оконная развёртка; физическая шкала недоступна.");
        return new[] {2d,4d,8d}[tb % 3] * Math.Pow(10, -9 + tb / 3);
    }
    public double Volts(int ch, byte sample) => (unchecked((sbyte)sample) - this[$"VERT-CH{ch}-POS"]) / 25d * VoltsPerDiv(ch);
    public double Time(int index, int count) => this["HORIZ-TRIGTIME"] * 1e-12 + (index - count / 2d) * SecondsPerDiv() * (this["CONTROL-DISP-MENU"] == 1 ? 16 : 19.2) / count;
}
