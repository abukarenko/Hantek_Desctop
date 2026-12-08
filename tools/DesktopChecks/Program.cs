using HantekUsb;
using System.Text;
using System.Globalization;
using System.Buffers.Binary;

int passed=0;
void Test(string name,Action action){action();Console.WriteLine("PASS "+name);passed++;}
void Check(bool condition){if(!condition)throw new Exception("Assertion failed");}
Test("RGB565 framebuffer decodes red, green, blue without channel swap",()=>
{
    byte[] data=new byte[768000];data[0]=0;data[1]=0xF8;data[2]=0xE0;data[3]=7;data[4]=31;data[5]=0;
    using var image=ScreenImage.Decode(data);
    Check(image.Width==800&&image.Height==480&&image.GetPixel(0,0).ToArgb()==Color.Red.ToArgb()&&image.GetPixel(1,0).ToArgb()==Color.Lime.ToArgb()&&image.GetPixel(2,0).ToArgb()==Color.Blue.ToArgb());
});
Test("Physical estimator rejects a flat trace as a frequency source",()=>
{
    var raw=new byte[208];raw[1]=9;
    var capture=new Capture(1,Enumerable.Repeat((byte)0,3200).ToArray(),new Settings(raw),true,DateTimeOffset.Now);
    string text=Measurements.Describe(capture);Check(text.Contains("Частота —")&&text.Contains("Vpp 0"));
});
Test("Computed waveform labels changes during capture as unsupported",()=>
{
    var capture=new Capture(1,[1,2],new Settings(new byte[208]),false,DateTimeOffset.Now);
    Check(Measurements.Describe(capture).Contains("настройки менялись"));
});
Test("CSV has one signed sample per line and preserves settings metadata",()=>
{
    string folder=Path.Combine(Path.GetTempPath(),"HantekDesktopCheck_"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
    string path=Path.Combine(folder,"trace.csv");
    try
    {
        var raw=new byte[208];raw[1]=9;
        Workbench.ExportCsv(path,[new Capture(1,[128,255,0,127],new Settings(raw),true,DateTimeOffset.Now)]);
        string[] lines=File.ReadAllLines(path);Check(lines.Length==6&&lines[2].Contains(",0,-128,")&&lines[3].Contains(",1,-1,")&&File.Exists(path+".settings.json"));
    }
    finally{File.Delete(path);File.Delete(path+".settings.json");Directory.Delete(folder);}
});
Console.WriteLine($"{passed} desktop checks passed; no hardware settings changed.");
if(args.Length==1)
{
    Exception? error=null;
    var thread=new Thread(()=>
    {
        try
        {
            ApplicationConfiguration.Initialize();Directory.CreateDirectory(args[0]);
            using var form=new MainForm(false);form.Show();Application.DoEvents();
            var tabs=form.Controls[0].Controls.OfType<TabControl>().Single();
            for(int i=0;i<tabs.TabPages.Count;i++)
            {
                tabs.SelectedIndex=i;Application.DoEvents();form.SavePreview(Path.Combine(args[0],$"tab-{i+1}.png"));
            }
            form.QuitAsync().GetAwaiter().GetResult();
        }
        catch(Exception ex){error=ex;}
    });
    thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
    if(error!=null)throw error;
    Console.WriteLine("Rendered all five tabs at 600x500.");
}
