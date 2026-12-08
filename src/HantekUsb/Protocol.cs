using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HantekUsb;

public record Packet(byte Command, byte[] Payload);
public record ScreenFrame(byte[] Rgb565, bool StreamChecksumMatches);
public static class Framing
{
    public static byte[] Build(byte command, params byte[] payload)
    {
        if (payload.Length > 65533) throw new ArgumentOutOfRangeException(nameof(payload));
        byte[] b = new byte[payload.Length + 5];
        b[0] = 0x53;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)(payload.Length + 2));
        b[3] = command; payload.CopyTo(b, 4);
        b[^1] = unchecked((byte)b[..^1].Sum(x => (int)x)); return b;
    }
}
public sealed class Deframer
{
    readonly List<byte> buffer = [];
    public void Clear() => buffer.Clear();
    public IEnumerable<Packet> Feed(byte[] bytes)
    {
        buffer.AddRange(bytes);
        if (buffer.Count > 131072) throw new IOException("Переполнение буфера протокола.");
        while (buffer.Count > 0)
        {
            if (buffer[0] != 0x53) throw new IOException("Неверный маркер ответа USB.");
            if (buffer.Count < 4) yield break;
            int n = buffer[1] + (buffer[2] << 8);
            if (n < 2) throw new IOException("Неверная длина пакета.");
            if (buffer.Count < n + 3) yield break;
            byte[] b = buffer.GetRange(0, n + 3).ToArray();
            if (unchecked((byte)b[..^1].Sum(x => (int)x)) != b[^1])
                throw new IOException("Ошибка контрольной суммы ответа.");
            buffer.RemoveRange(0, n + 3);
            yield return new(b[3], b[4..^1]);
        }
    }
}
public interface ITransport : IDisposable
{
    void Write(byte[] bytes);
    byte[] Read();
}
public sealed class Scope : IDisposable
{
    readonly ITransport transport;
    readonly Deframer parser = new();
    readonly Queue<Packet> pending = new();
    byte? optionalEndSource;
    long lastIo;
    public Action<string>? Log;
    public Scope(ITransport transport) => this.transport = transport;
    void Send(byte cmd, params byte[] payload)
    {
        int delay = 130 - (int)Stopwatch.GetElapsedTime(lastIo).TotalMilliseconds;
        if (delay > 0) Thread.Sleep(delay);
        var bytes = Framing.Build(cmd, payload);
        Log?.Invoke("TX " + Convert.ToHexString(bytes));
        transport.Write(bytes); lastIo = Stopwatch.GetTimestamp();
    }
    Packet Receive(byte expected, int timeoutMs = 4000, bool sync = false)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            if (pending.TryDequeue(out var packet))
            {
                if (optionalEndSource is byte oldSource)
                {
                    optionalEndSource = null;
                    if (packet.Command == 0x82 && packet.Payload.SequenceEqual(new byte[] { 2, oldSource })) continue;
                }
                if (packet.Command != expected)
                {
                    if (packet.Command == 0x92 && packet.Payload.Length == 2 && packet.Payload[0] == 1 && packet.Payload[1] <= 1)
                    {
                        Log?.Invoke($"STATUS: флаг передачи/панели = {packet.Payload[1]}."); continue;
                    }
                    if (sync || packet.Command is 0x80 or 0x81 or 0x82 or 0x93)
                    {
                        Log?.Invoke($"RX: пропущен запоздалый ответ 0x{packet.Command:X2}; ожидался 0x{expected:X2}."); continue;
                    }
                    throw new IOException($"Неожиданный ответ 0x{packet.Command:X2}, ожидался 0x{expected:X2}.");
                }
                return packet;
            }
            var bytes = transport.Read();
            if (bytes.Length == 0) continue;
            lastIo = Stopwatch.GetTimestamp();
            Log?.Invoke($"RX {bytes.Length} bytes: {Convert.ToHexString(bytes.AsSpan(0, Math.Min(32, bytes.Length)))}");
            foreach (var p in parser.Feed(bytes)) pending.Enqueue(p);
        }
        throw new TimeoutException("Прибор не ответил за отведённое время.");
    }
    public void Sync()
    {
        // Drain the device, not just WinUSB's local cache, before a new session.
        var drain = Stopwatch.StartNew();
        while (drain.ElapsedMilliseconds < 1500)
        {
            byte[] old = transport.Read();
            if (old.Length == 0) break;
            Log?.Invoke($"SYNC: отброшено {old.Length} байт предыдущего сеанса.");
            lastIo = Stopwatch.GetTimestamp();
        }
        parser.Clear(); pending.Clear(); optionalEndSource = null;
        for (byte attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                byte[] nonce = [0xA5, attempt, ..RandomNumberGenerator.GetBytes(6)];
                Send(0, nonce);
                var window = Stopwatch.StartNew();
                while (window.ElapsedMilliseconds < 1000)
                    if (Receive(0x80, Math.Max(1, 1000 - (int)window.ElapsedMilliseconds), true).Payload.SequenceEqual(nonce)) return;
            }
            catch (TimeoutException) { }
            parser.Clear(); pending.Clear();
        }
        throw new IOException("USB открыт, но Echo не подтверждён. Проверьте кабель и закройте другое ПО осциллографа.");
    }
    public Settings ReadSettings()
    {
        Send(1); return new(Receive(0x81).Payload);
    }
    public byte[] ReadChannel(int channel)
    {
        if (channel is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channel));
        byte source = (byte)(channel - 1);
        Send(2, 1, source);
        var timer = Stopwatch.StartNew();
        int count = -1; List<byte> samples = [];
        while (timer.ElapsedMilliseconds < 10000)
        {
            byte[] p = Receive(0x82).Payload;
            if (p.Length == 0) throw new IOException("Пустой пакет осциллограммы.");
            switch (p[0])
            {
                case 0:
                    if (p.Length != 4 || count != -1) throw new IOException("Неверное начало осциллограммы.");
                    count = p[1] | p[2] << 8 | p[3] << 16;
                    if (count <= 0 || count > 40000) throw new IOException("Недопустимое число отсчётов.");
                    break;
                case 1:
                    if (p.Length < 3 || p[1] != source || count < 0 || samples.Count + p.Length - 2 > count)
                        throw new IOException("Неверный блок отсчётов.");
                    samples.AddRange(p[2..]); break;
                case 3:
                    if (p.Length != 2 || p[1] != source || count != -1) throw new IOException("Неверный ответ «нет данных».");
                    // Actual DSO5102P returns 82 03 src with no END when off.
                    // Tolerate one optional trailing END from other firmware.
                    optionalEndSource = source; return [];
                case 2:
                    if (p.Length != 2 || p[1] != source) throw new IOException("Неверное завершение осциллограммы.");
                    if (count < 0 || samples.Count != count) throw new IOException("Неполная осциллограмма.");
                    return samples.ToArray();
                default: throw new IOException("Неизвестный блок осциллограммы.");
            }
        }
        throw new TimeoutException("Передача осциллограммы не завершена.");
    }
    public void PressKey(byte key)
    {
        if (key is not (0 or 12 or 17 or 18 or 19 or 40 or 41)) throw new InvalidOperationException("Команда не входит в подтверждённый список прототипа.");
        Send(0x13, key, 1);
        var p = Receive(0x93);
        if (p.Payload.Length != 1) throw new IOException("Неожиданный ответ на нажатие клавиши.");
        Thread.Sleep(180); // never automatically retry a state-changing key
    }
    public ScreenFrame ReadScreen()
    {
        Send(0x20);
        var timer = Stopwatch.StartNew();
        using var data = new MemoryStream(768000);
        while (timer.ElapsedMilliseconds < 30000)
        {
            var payload = Receive(0xA0, Math.Max(1,Math.Min(4000,30000-(int)timer.ElapsedMilliseconds))).Payload;
            if (payload.Length < 2) throw new IOException("Пустой блок снимка.");
            if (payload[0] == 1)
            {
                if (data.Length + payload.Length - 1 > 768000) throw new IOException("Снимок превышает 800×480 RGB565.");
                data.Write(payload,1,payload.Length-1);
            }
            else if (payload[0] == 2 && payload.Length == 2)
            {
                if (data.Length != 768000) throw new IOException($"Неполный снимок: {data.Length}/768000 байт.");
                byte[] raw = data.ToArray();
                bool checksum = unchecked((byte)raw.Sum(x => (int)x)) == payload[1];
                if (!checksum) Log?.Invoke("SCREEN: итоговая сумма отличается — экран менялся при передаче; суммы пакетов проверены.");
                return new(raw, checksum);
            }
            else throw new IOException("Неизвестный блок снимка.");
        }
        throw new TimeoutException("Снимок не получен за 30 секунд.");
    }
    public Settings SetTimebase(int target)
    {
        if (target is < 0 or > 31) throw new ArgumentOutOfRangeException(nameof(target));
        var settings = ReadSettings();
        for (int step = 0; step < 32 && settings["HORIZ-TB"] != target; step++)
        {
            long before = settings["HORIZ-TB"];
            if (before is < 0 or > 31) throw new IOException("Неизвестный индекс развёртки.");
            PressKey(before < target ? (byte)41 : (byte)40);
            var wait = Stopwatch.StartNew();
            do { settings = ReadSettings(); if (settings["HORIZ-TB"] != before) break; Thread.Sleep(150); }
            while(wait.ElapsedMilliseconds < 1500);
            if (settings["HORIZ-TB"] == before) throw new IOException("Шаг развёртки не подтверждён чтением. Команда не повторена.");
        }
        if (settings["HORIZ-TB"] != target) throw new IOException("Целевая развёртка не достигнута.");
        return settings;
    }
    public Settings SetVertical(IReadOnlyDictionary<string,long> changes)
    {
        var settings = ReadSettings();
        // Avoid full-block writes in the Acquire and Save/Recall menus.
        if (settings["CONTROL-MENUID"] is 17 or 47 or 48)
            throw new IOException("Закройте меню Acquire или Save/Recall на приборе перед применением профиля.");
        if (settings["ACQURIE-STORE-DEPTH"] is not (0 or 2 or 4))
            throw new IOException("Для записи профиля нужна стандартная глубина 4K/20K/40K.");
        if(settings["ACQURIE-STORE-DEPTH"]==4 && new[]{1,2}.Count(c=>changes.TryGetValue($"VERT-CH{c}-DISP",out long value)?value==1:settings[$"VERT-CH{c}-DISP"]==1)>1)
            throw new IOException("Глубина 40K поддерживает только один канал; выберите 4K/20K на приборе.");
        var raw = settings.EncodeVertical(changes);
        Send(0x11, raw);
        if (!Receive(0x91).Payload.SequenceEqual(new byte[] {0})) throw new IOException("Прибор отклонил настройки.");
        Thread.Sleep(400); Sync();
        var actual = ReadSettings();
        if (changes.Any(c => actual[c.Key] != c.Value)) throw new IOException("Часть настроек не подтвердилась. Профиль мог примениться частично.");
        return actual;
    }
    public void Dispose() => transport.Dispose();
}
