using HantekUsb;
using System.Buffers.Binary;

int passed = 0;
void Test(string name, Action action) { action(); Console.WriteLine("PASS " + name); passed++; }
void Check(bool condition) { if (!condition) throw new Exception("Assertion failed"); }
void Throws<T>(Action action) where T:Exception { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
byte[] Reply(byte command, params byte[] p) => Framing.Build(command, p);
Test("Independent golden Echo frame", () => Check(Framing.Build(0, 0x55, 0xAA).SequenceEqual(new byte[] {0x53,4,0,0,0x55,0xAA,0x56})));
Test("All split boundaries and coalesced replies", () =>
{
    byte[] stream = [..Reply(0x80, 1,2,3), ..Reply(0x81, 9,8)];
    for (int split = 0; split <= stream.Length; split++)
    {
        var d = new Deframer(); var packets = d.Feed(stream[..split]).Concat(d.Feed(stream[split..])).ToArray();
        Check(packets.Length == 2 && packets[0].Payload.SequenceEqual(new byte[] {1,2,3}) && packets[1].Command == 0x81);
    }
});
Test("Bad checksum rejected, including wildcard", () =>
{
    var b = Reply(0x80, 2); b[^1] = 0x66;
    Throws<IOException>(() => new Deframer().Feed(b).ToArray());
});
Test("Wrong marker and impossible length rejected", () =>
{
    Throws<IOException>(() => new Deframer().Feed([0x43,2,0,0,0]).ToArray());
    Throws<IOException>(() => new Deframer().Feed([0x53,1,0,0]).ToArray());
});
Test("First Echo lost, retry with distinct nonce", () =>
{
    using var fake = new Fake();
    fake.OnWrite = b => { if (b[5] != 0) fake.Enqueue(Reply(0x80, b[4..^1])); };
    using var s = new Scope(fake); s.Sync(); Check(fake.Writes.Count == 2);
});
Test("Fragmented multi-block CH2 with signed samples", () =>
{
    using var fake = new Fake();
    fake.Enqueue(Reply(0x82,0,4,0,0), Reply(0x82,1,1,128,255), Reply(0x82,1,1,0,127), Reply(0x82,2,1));
    using var s = new Scope(fake); var samples = s.ReadChannel(2);
    Check(samples.SequenceEqual(new byte[] {128,255,0,127}));
    Check(fake.Writes[0].SequenceEqual(Framing.Build(2,1,1)));
});
Test("No-data END consumed before next settings transaction", () =>
{
    using var fake = new Fake(); fake.Enqueue(Reply(0x82,3,0), Reply(0x82,2,0), Reply(0x81,new byte[208]));
    using var s = new Scope(fake); Check(s.ReadChannel(1).Length == 0); Check(s.ReadSettings().Raw.Length == 208);
});
Test("Captured hardware no-data reply has no END", () =>
{
    using var fake = new Fake();
    fake.Enqueue(Convert.FromHexString("530400820300DC"), Reply(0x81,new byte[208]));
    using var s = new Scope(fake); Check(s.ReadChannel(1).Length == 0); Check(s.ReadSettings().Raw.Length == 208);
});
Test("Observed unsolicited panel-status does not replace settings reply", () =>
{
    using var fake = new Fake(); fake.Enqueue(Convert.FromHexString("530400920100EA"), Reply(0x81,new byte[208]));
    using var s = new Scope(fake); Check(s.ReadSettings().Raw.Length == 208);
});
Test("Incomplete waveform never returned", () =>
{
    using var fake = new Fake(); fake.Enqueue(Reply(0x82,0,5,0,0),Reply(0x82,1,0,1,2),Reply(0x82,2,0));
    using var s = new Scope(fake); Throws<IOException>(() => s.ReadChannel(1));
});
Test("Wrong source rejected", () =>
{
    using var fake = new Fake(); fake.Enqueue(Reply(0x82,0,1,0,0),Reply(0x82,1,1,42));
    using var s = new Scope(fake); Throws<IOException>(() => s.ReadChannel(1));
});
Test("Oversize declaration rejected", () =>
{
    using var fake = new Fake(); fake.Enqueue(Reply(0x82,0,0xFF,0xFF,0xFF));
    using var s = new Scope(fake); Throws<IOException>(() => s.ReadChannel(1));
});
Test("Unsafe key blocked before USB write", () =>
{
    using var fake = new Fake(); using var s = new Scope(fake);
    Throws<InvalidOperationException>(() => s.PressKey(21)); Check(fake.Writes.Count == 0);
});
Test("State-changing timeout never retried", () =>
{
    using var fake = new Fake(); using var s = new Scope(fake);
    Throws<TimeoutException>(() => s.PressKey(19)); Check(fake.Writes.Count == 1);
});
Test("Wrong settings length rejected", () => Throws<IOException>(() => new Settings(new byte[207])));
Test("Screenshot chunks assemble exact RGB565 payload", () =>
{
    byte[] raw=Enumerable.Range(0,768000).Select(i=>(byte)(i%251)).ToArray();
    using var fake=new Fake();
    for(int i=0;i<raw.Length;i+=10208)fake.Enqueue(Reply(0xA0,new byte[]{1}.Concat(raw[i..Math.Min(i+10208,raw.Length)]).ToArray()));
    fake.Enqueue(Reply(0xA0,2,unchecked((byte)raw.Sum(x=>(int)x))));
    using var scope=new Scope(fake);var screen=scope.ReadScreen();
    Check(screen.Rgb565.SequenceEqual(raw) && screen.StreamChecksumMatches);
    Check(fake.Writes[0].SequenceEqual(Convert.FromHexString("5302002075")));
});
Test("Incomplete screenshot is rejected", () =>
{
    using var fake=new Fake();fake.Enqueue(Reply(0xA0,1,1,2),Reply(0xA0,2,3));
    using var scope=new Scope(fake);Throws<IOException>(()=>scope.ReadScreen());
});
Test("Vertical encoder preserves all other settings bytes", () =>
{
    byte[] raw=Enumerable.Range(0,208).Select(i=>(byte)i).ToArray();var settings=new Settings(raw);
    var changed=settings.EncodeVertical(new Dictionary<string,long>{{"VERT-CH1-VB",9},{"VERT-CH2-COUP",1}});
    for(int i=0;i<208;i++)Check(changed[i]==(i==1?9:i==12?1:raw[i]));
    Throws<ArgumentException>(()=>settings.EncodeVertical(new Dictionary<string,long>{{"ACQURIE-STORE-DEPTH",2}}));
    Throws<ArgumentException>(()=>settings.EncodeVertical(new Dictionary<string,long>{{"VERT-CH1-VB",255}}));
});
Test("Preset scales respect existing probe factors", () =>
{
    Check(Settings.VoltageIndex(1,1)==6);Check(Settings.VoltageIndex(.02,1)==1);
    Throws<IOException>(()=>Settings.VoltageIndex(.02,3));
});
Test("Autoset and measurement menu use documented key codes", () =>
{
    using var fake=new Fake();fake.OnWrite=b=>fake.Enqueue(Reply(0x93,5));using var scope=new Scope(fake);
    scope.PressKey(17);scope.PressKey(12);
    Check(fake.Writes[0].SequenceEqual(Framing.Build(0x13,17,1)) && fake.Writes[1].SequenceEqual(Framing.Build(0x13,12,1)));
});
Test("208-byte layout and signed physical scaling", () =>
{
    byte[] raw = new byte[208]; raw[1] = 9; raw[5] = 1;
    BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(8), -25);
    // HORIZ-TB and menu offsets are independently counted from protocol.inf.
    var initial = new Settings(raw); Check(initial.Values.Count > 100 && initial["VERT-CH1-POS"] == -25);
    Check(initial.Volts(1, 0) == 10); Check(initial.Volts(1, 231) == 0);
    Check(Math.Abs(initial.SecondsPerDiv() - 2e-9) < 1e-20);
    Check(Math.Abs(initial.Time(0,3200) + 19.2e-9) < 1e-20);
});
Console.WriteLine($"{passed} tests passed. No physical hardware tested.");

sealed class Fake : ITransport
{
    readonly Queue<byte[]> reads = new();
    public List<byte[]> Writes = [];
    public Action<byte[]>? OnWrite;
    public void Enqueue(params byte[][] frames)
    {
        byte[] all = frames.SelectMany(x => x).ToArray();
        for (int i = 0; i < all.Length; i += 7) reads.Enqueue(all[i..Math.Min(i+7,all.Length)]);
    }
    public void Write(byte[] bytes) { Writes.Add(bytes); OnWrite?.Invoke(bytes); }
    public byte[] Read() { if (reads.TryDequeue(out var b)) return b; Thread.Sleep(20); return []; }
    public void Dispose() { }
}
