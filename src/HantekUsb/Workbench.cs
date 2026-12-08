using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HantekUsb;

public record Capture(int Channel, byte[] Samples, Settings Settings, bool Stable, DateTimeOffset Time);
public record Preset(string Name, string Description, double VoltsPerDiv, int Timebase, byte Coupling, bool BandwidthLimit)
{
    public override string ToString() => Name;
    public static Preset[] All = [
        new("CMOS 3,3 В", "0,5 В/дел · 20 мкс/дел · DC", .5, 12, 0, false),
        new("TTL / CMOS 5 В", "1 В/дел · 20 мкс/дел · DC", 1, 12, 0, false),
        new("Аналоговый сигнал", "0,2 В/дел · 2 мс/дел · DC", .2, 18, 0, false),
        new("Выход БП", "1 В/дел · 200 мкс/дел · DC · 20 МГц", 1, 15, 0, true),
        new("Пульсации БП", "20 мВ/дел · 200 мкс/дел · AC · 20 МГц", .02, 15, 1, true),
        new("Длительный процесс", "1 В/дел · 2 с/дел · DC", 1, 27, 0, false),
        new("Очень медленный процесс", "1 В/дел · 20 с/дел · DC", 1, 30, 0, false)
    ];
}
public static class ScreenImage
{
    public static Bitmap Decode(byte[] raw)
    {
        if(raw.Length != 768000) throw new IOException("Неверный размер RGB565.");
        var bitmap = new Bitmap(800,480,PixelFormat.Format32bppArgb);
        var pixels = new byte[800*480*4];
        for(int i=0;i<800*480;i++)
        {
            int rgb = raw[2*i] | raw[2*i+1]<<8;
            int r=(rgb>>11)&31, g=(rgb>>5)&63, b=rgb&31;
            pixels[4*i]=(byte)((b<<3)|(b>>2)); pixels[4*i+1]=(byte)((g<<2)|(g>>4));
            pixels[4*i+2]=(byte)((r<<3)|(r>>2)); pixels[4*i+3]=255;
        }
        var bits=bitmap.LockBits(new Rectangle(0,0,800,480),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
        try { Marshal.Copy(pixels,0,bits.Scan0,pixels.Length); }
        finally { bitmap.UnlockBits(bits); }
        return bitmap;
    }
}
public sealed class Workbench : IAsyncDisposable
{
    readonly SemaphoreSlim gate = new(1,1);
    Scope? scope;
    public bool Connected => scope != null;
    public bool Busy => gate.CurrentCount == 0;
    public Settings? LastSettings {get; private set;}
    public Capture[] Captures {get; private set;} = [];
    public string? LastScreen {get; private set;}
    public string CaptureDirectory {get;set;} = Path.Combine(AppContext.BaseDirectory,"captures");
    public event Action<string>? Logged;
    public event Action? Changed;
    public string Status {get;private set;} = "Поиск осциллографа…";
    public readonly List<string> Journal = [];
    public void Log(string message)
    {
        string line = $"{DateTimeOffset.Now:HH:mm:ss.fff} {message}";
        lock(Journal) { Journal.Add(line); if(Journal.Count>2000) Journal.RemoveAt(0); }
        Logged?.Invoke(line);
    }
    void SetStatus(string status)
    {
        if(Status != status) { Status=status; Changed?.Invoke(); }
    }
    void EnsureConnected()
    {
        if(scope != null) return;
        var devices=Devices.Find();
        if(devices.Count==0) throw new IOException("Осциллограф не найден. Ожидание USB…");
        if(devices.Count!=1) throw new IOException("Найдено несколько приборов 049F:505A; оставьте подключённым один.");
        Scope? next=null;
        try
        {
            next=new Scope(new WinUsbTransport(devices[0])) {Log=Log};
            next.Sync(); LastSettings=next.ReadSettings(); scope=next; next=null;
            SetStatus("DSO5102P подключён · WinUSB"); Log("Автоподключение: Echo и настройки подтверждены.");
        }
        finally { next?.Dispose(); }
    }
    async Task<T> Use<T>(Func<Scope,T> action)
    {
        await gate.WaitAsync();
        try
        {
            return await Task.Run(() => { EnsureConnected(); return action(scope!); });
        }
        catch(Exception ex)
        {
            scope?.Dispose(); scope=null; LastSettings=null;
            if(Status != ex.Message) Log(ex.Message);
            SetStatus(ex.Message); throw;
        }
        finally {gate.Release(); Changed?.Invoke();}
    }
    public Task<Settings> ConnectAsync() => Use(s=>LastSettings=s.ReadSettings());
    public Task<Settings> KeyAsync(byte key) => Use(s=>
    {
        s.PressKey(key); LastSettings=s.ReadSettings();
        Log($"Клавиша {key}: ACK. Настройки перечитаны."); return LastSettings;
    });
    public Task<Settings> ApplyAsync(Preset preset, int[] channels) => Use(s=>
    {
        if(channels.Length==0 || channels.Any(c=>c is not (1 or 2))) throw new ArgumentException("Неверные каналы.");
        var before=s.ReadSettings();
        if(before["ACQURIE-STORE-DEPTH"]==4 && channels.Any(c=>before[$"VERT-CH{c}-DISP"]==0))
            throw new IOException("Для включения второго канала сначала выберите глубину 4K или 20K на приборе.");
        var changes = new Dictionary<string,long>();
        foreach(int c in channels)
        {
            if(before[$"VERT-CH{c}-FINE"]!=0 || before[$"VERT-CH{c}-RPHASE"]!=0)
                throw new IOException("Для профиля выключите плавное усиление и инверсию выбранного канала.");
            changes[$"VERT-CH{c}-DISP"]=1;
            changes[$"VERT-CH{c}-VB"]=Settings.VoltageIndex(preset.VoltsPerDiv,before[$"VERT-CH{c}-PROBE"]);
            changes[$"VERT-CH{c}-COUP"]=preset.Coupling;
            changes[$"VERT-CH{c}-20MHZ"]=preset.BandwidthLimit ? 1:0;
        }
        s.SetVertical(changes); LastSettings=s.SetTimebase(preset.Timebase);
        Log("Применён профиль: "+preset.Name+"; настройки подтверждены чтением. Щупы и триггер сохранены.");
        return LastSettings;
    });
    public Task<Capture[]> ReadWavesAsync() => Use(s=>
    {
        List<Capture> result=[];
        foreach(int channel in new[]{1,2})
        {
            var before=s.ReadSettings(); var time=DateTimeOffset.Now;
            var samples=s.ReadChannel(channel); var after=s.ReadSettings(); LastSettings=after;
            if(samples.Length==0) {Log($"CH{channel}: нет новых данных.");continue;}
            bool stable=before.Values.Keys.Where(k=>k.StartsWith($"VERT-CH{channel}-") || k.StartsWith("HORIZ-") || k=="CONTROL-DISP-MENU").All(k=>before[k]==after[k]);
            result.Add(new(channel,samples,before,stable,time)); Log($"CH{channel}: {samples.Length} отсчётов.");
        }
        Captures=result.ToArray(); return Captures;
    });
    public Task<string> ScreenshotAsync(string? destination=null) => Use(s=>
    {
        var started=DateTimeOffset.Now;
        LastSettings=s.ReadSettings(); var screen=s.ReadScreen();
        string path=Path.GetFullPath(destination ?? Path.Combine(CaptureDirectory,$"DSO5102P_{started:yyyyMMdd_HHmmss_fff}.png"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using var image=ScreenImage.Decode(screen.Rgb565); image.Save(temp,ImageFormat.Png);
            File.Move(temp,path,true);
        }
        finally {if(File.Exists(temp)) File.Delete(temp);}
        File.WriteAllText(path+".json",JsonSerializer.Serialize(new { Model="Hantek DSO5102P", Started=started, Finished=DateTimeOffset.Now, Width=800, Height=480, screen.StreamChecksumMatches, AtomicFrame=false, Settings=LastSettings.Values },new JsonSerializerOptions{WriteIndented=true}));
        LastScreen=path; Log("Снимок экрана: "+path); return path;
    });
    public static void ExportCsv(string path,IEnumerable<Capture> captures)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer=new StreamWriter(path,false,new UTF8Encoding(true));
        writer.WriteLine("# sequential display-window samples; physical scaling from community 3.40.0 profile, not calibrated here");
        writer.WriteLine("channel,capture_time,index,raw_int8,time_s,volts,scale_status");
        foreach(var c in captures)
        {
            bool scaled=c.Stable;
            try{c.Settings.VoltsPerDiv(c.Channel);c.Settings.SecondsPerDiv();}catch(IOException){scaled=false;}
            for(int i=0;i<c.Samples.Length;i++)
            {
                string t=scaled?c.Settings.Time(i,c.Samples.Length).ToString("R",CultureInfo.InvariantCulture):"";
                string v=scaled?c.Settings.Volts(c.Channel,c.Samples[i]).ToString("R",CultureInfo.InvariantCulture):"";
                writer.WriteLine($"CH{c.Channel},{c.Time:O},{i},{unchecked((sbyte)c.Samples[i])},{t},{v},{(scaled?"profile_unverified":"raw_only")}");
            }
        }
        File.WriteAllText(path+".settings.json",JsonSerializer.Serialize(captures.Select(c=>new{c.Channel,c.Time,c.Stable,Hex=Convert.ToHexString(c.Settings.Raw),c.Settings.Values}),new JsonSerializerOptions{WriteIndented=true}));
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try{scope?.Dispose();scope=null;}finally{gate.Release();}
    }
}
public static class Measurements
{
    public static string Describe(Capture c)
    {
        if(!c.Stable) return $"CH{c.Channel}: настройки менялись при чтении. Доступны только исходные отсчёты.";
        try
        {
            var v=c.Samples.Select(b=>c.Settings.Volts(c.Channel,b)).ToArray();
            if(v.Length<2)return $"CH{c.Channel}: недостаточно данных.";
            double min=v.Min(),max=v.Max(),mean=v.Average(),rms=Math.Sqrt(v.Average(x=>x*x));
            double dt=c.Settings.Time(1,v.Length)-c.Settings.Time(0,v.Length);
            string frequency="—";
            if((c.Samples.Max(b=>(int)unchecked((sbyte)b))-c.Samples.Min(b=>(int)unchecked((sbyte)b)))>=6)
            {
                double mid=(min+max)/2,h=(max-min)*.1; List<double> edges=[]; bool armed=false;
                for(int i=1;i<v.Length;i++)
                {
                    if(v[i]<mid-h)armed=true;
                    if(armed && v[i]>=mid+h){edges.Add(i);armed=false;}
                }
                if(edges.Count>=3)
                {
                    var periods=edges.Zip(edges.Skip(1),(a,b)=>(b-a)*dt).ToArray(); double period=periods.Average();
                    if(period>0 && Math.Sqrt(periods.Average(p=>(p-period)*(p-period)))/period<.1)frequency=$"≈ {1/period:G5} Гц; T ≈ {period:G5} с";
                }
            }
            return $"CH{c.Channel} · {v.Length} отсчётов · {c.Time:HH:mm:ss}\r\n"+
                $"Min {min:G5} В    Max {max:G5} В    Vpp {max-min:G5} В\r\nСреднее {mean:G5} В    RMS {rms:G5} В\r\nЧастота {frequency}\r\nОкно {dt*v.Length:G5} с · расчёт по экранным данным";
        }
        catch(IOException ex){return $"CH{c.Channel}: {ex.Message}";}
    }
}
