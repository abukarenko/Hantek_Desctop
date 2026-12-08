using System.Diagnostics;
using System.Text.Json;

namespace HantekUsb;

internal static class Program
{
    public const string InstanceName=@"Local\HantekUsb.Workbench.Desktop.v2";
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if(args.Length==2 && args[0]=="--diagnose")
        {
            File.WriteAllText(args[1],JsonSerializer.Serialize(new{Time=DateTimeOffset.Now,Devices=Devices.Find()},new JsonSerializerOptions{WriteIndented=true}));return;
        }
        if(args.Length==2 && args[0] is "--screenshot" or "--capture" or "--status")
        {
            var request=new AgentRequest(args[0][2..],Path.GetFullPath(args[1]));
            AgentResponse response;
            try
            {
                response=AgentBridge.TryRequest(request).GetAwaiter().GetResult() ?? Standalone(request);
            }
            catch(Exception ex){response=new(false,ex.Message);}
            string result=request.Path+".result.json";
            Directory.CreateDirectory(Path.GetDirectoryName(result)!);
            File.WriteAllText(result,JsonSerializer.Serialize(response,new JsonSerializerOptions{WriteIndented=true}));
            Environment.ExitCode=response.Success?0:1;return;
        }
        bool smoke=args.Length==2 && args[0] is "--smoke" or "--verify-ui";
        if(smoke)
        {
            using var form=new MainForm(false);
            if(args[0]=="--verify-ui")
            {
                form.Shown+=async (_,_)=>
                {
                    try{await form.VerifyAsync();form.SavePreview(args[1]);}
                    catch(Exception ex){File.WriteAllText(args[1]+".error.txt",ex.ToString());Environment.ExitCode=1;}
                    finally{await form.QuitAsync();}
                };
                Application.Run(form);
            }
            else{form.Show();Application.DoEvents();form.SavePreview(args[1]);form.QuitAsync().GetAwaiter().GetResult();}
            return;
        }
        using var instance=new Mutex(true,InstanceName,out bool first);
        if(!first){AgentBridge.TryRequest(new("show",null),4000).GetAwaiter().GetResult();return;}
        try{Application.Run(new MainForm());}finally{instance.ReleaseMutex();}
    }
    static AgentResponse Standalone(AgentRequest request)
    {
        // Desktop owns this mutex; do not open a second USB session during startup.
        using var instance=new Mutex(true,InstanceName,out bool first);
        if(!first)return AgentBridge.TryRequest(request,6000).GetAwaiter().GetResult()??new(false,"Приложение запущено, но ещё не отвечает. Повторите запрос.");
        try
        {
            var bench=new Workbench();
            try{return AgentBridge.Execute(bench,request).GetAwaiter().GetResult();}
            finally{bench.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        }
        finally{instance.ReleaseMutex();}
    }
}

public sealed class MainForm : Form
{
    readonly Workbench bench=new();
    readonly TabControl tabs=new(){Dock=DockStyle.Fill,Font=new Font("Segoe UI",9)};
    readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    readonly Label caption=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    readonly Label scales=new(){AutoSize=true,MaximumSize=new Size(540,36)};
    readonly TextBox journal=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Font=new Font("Consolas",8),BackColor=Color.FromArgb(22,28,39),ForeColor=Color.Gainsboro};
    readonly TextBox measured=new(){Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Font=new Font("Consolas",9),BackColor=Color.FromArgb(22,28,39),ForeColor=Color.Gainsboro,Text="Нажмите «Измерить» для чтения CH1/CH2.\r\nVpp, Min/Max, среднее, RMS, оценка частоты.\r\nРасчёт по видимому окну; каналы читаются последовательно."};
    readonly Preview preview=new(){Dock=DockStyle.Fill};
    readonly List<Button> deviceButtons=[];
    readonly CheckBox live=new(){Text="Обновлять экран",AutoSize=true};
    readonly CheckBox ch1=new(){Text="CH1",Checked=true,AutoSize=true};
    readonly CheckBox ch2=new(){Text="CH2",Checked=true,AutoSize=true};
    readonly NumericUpDown interval=new(){Minimum=2,Maximum=3600,Value=10,Width=65};
    readonly Label recordInfo=new(){AutoSize=true,MaximumSize=new Size(540,50)};
    readonly Button recordButton;
    readonly NotifyIcon? tray;
    readonly ToolTip hints=new();
    readonly System.Windows.Forms.Timer timer=new(){Interval=1000};
    readonly AgentBridge? bridge;
    bool uiBusy,allowClose,quitting,recording;
    int recorded;
    DateTime nextConnect=DateTime.MinValue,nextHealth=DateTime.MinValue,nextLive=DateTime.MinValue,nextRecord;
    string? loadedPath;
    DateTime loadedWrite;
    readonly bool desktop;
    public MainForm(bool desktop=true)
    {
        this.desktop=desktop;
        Text="Hantek • рабочий стол 0.2.1";Font=new Font("Segoe UI",9);
        BackColor=Color.FromArgb(15,21,31);ForeColor=Color.Gainsboro;
        AutoScaleMode=AutoScaleMode.Dpi;Size=new Size(600,500);MinimumSize=new Size(540,460);
        StartPosition=FormStartPosition.CenterScreen;
        using(var iconStream=typeof(MainForm).Assembly.GetManifestResourceStream("HantekUsb.assets.hantek.ico")!)
        using(var sourceIcon=new Icon(iconStream)) Icon=(Icon)sourceIcon.Clone();
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5,Padding=new Padding(6)};
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,26));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,160));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,22));
        Controls.Add(root);root.Controls.Add(status,0,0);root.Controls.Add(tabs,0,1);
        var controls=Flow();root.Controls.Add(controls,0,2);root.Controls.Add(preview,0,3);root.Controls.Add(caption,0,4);
        var shots=Page("Снимки");var shotFlow=Flow();shots.Controls.Add(shotFlow);
        shotFlow.Controls.Add(Button("PNG",()=>Run(async()=>await TakeScreen()),true));
        shotFlow.Controls.Add(Button("В буфер",()=>Run(async()=>{await TakeScreen();using var image=new Bitmap(bench.LastScreen!);Clipboard.SetImage(image);}),true));
        shotFlow.Controls.Add(Button("Папка…",ChooseFolder));shotFlow.Controls.Add(live);
        var fullScreen=new CheckBox{Text="Весь экран",AutoSize=true};shotFlow.Controls.Add(fullScreen);
        fullScreen.CheckedChanged+=(_,_)=>{preview.FullScreen=fullScreen.Checked;preview.Invalidate();};
        var shotNote=new Label{Text="Настоящий экран прибора, 800×480. Снимки доступны Codex\r\nчерез команду --screenshot, в том числе когда окно в трее.",AutoSize=true,MaximumSize=new Size(540,40),Margin=new Padding(4,5,0,2)};
        shotFlow.SetFlowBreak(fullScreen,true);shotFlow.Controls.Add(shotNote);shotFlow.SetFlowBreak(shotNote,true);
        shotFlow.Controls.Add(scales);
        var profiles=Page("Профили");var profileFlow=Flow();profiles.Controls.Add(profileFlow);
        var presets=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=240,ForeColor=Color.Black,BackColor=Color.White};
        presets.Items.AddRange(Preset.All);presets.SelectedIndex=0;
        var description=new Label{Text=Preset.All[0].Description,AutoSize=true,Margin=new Padding(4,6,0,0)};
        profileFlow.Controls.Add(presets);profileFlow.Controls.Add(ch1);profileFlow.Controls.Add(ch2);
        profileFlow.Controls.Add(Button("Применить",()=>Run(async()=>
        {
            int[] channels=new[]{ch1.Checked?1:0,ch2.Checked?2:0}.Where(c=>c!=0).ToArray();
            await bench.ApplyAsync((Preset)presets.SelectedItem!,channels);await TakeScreen();
        }),true));
        profileFlow.SetFlowBreak(profileFlow.Controls[^1],true);
        profileFlow.Controls.Add(description);profileFlow.SetFlowBreak(description,true);
        profileFlow.Controls.Add(new Label{Text="Щупы, триггер, глубина памяти и второй невыбранный канал сохраняются.\r\nПрофили БП — для низковольтного выхода. Подключение не применяет профиль.",AutoSize=true,MaximumSize=new Size(540,50),Margin=new Padding(4,6,0,0)});
        presets.SelectedIndexChanged+=(_,_)=>description.Text=((Preset)presets.SelectedItem!).Description;
        var measurePage=Page("Измерения");measurePage.Controls.Add(measured);
        var recordingPage=Page("Запись");var recordFlow=Flow();recordingPage.Controls.Add(recordFlow);
        recordFlow.Controls.Add(new Label{Text="Снимок каждые",AutoSize=true,Margin=new Padding(4,7,0,0)});recordFlow.Controls.Add(interval);
        recordFlow.Controls.Add(new Label{Text="с",AutoSize=true,Margin=new Padding(0,7,4,0)});
        recordButton=Button("Начать",()=>{recording=!recording;if(recording){nextRecord=DateTime.Now;recorded=0;}RefreshUi();});recordFlow.Controls.Add(recordButton);
        recordFlow.Controls.Add(Button("Папка…",ChooseFolder));recordFlow.SetFlowBreak(recordFlow.Controls[^1],true);
        recordFlow.Controls.Add(recordInfo);recordFlow.SetFlowBreak(recordInfo,true);
        recordFlow.Controls.Add(new Label{Text="Сохраняет отдельные PNG и время получения. Работает в трее.\r\nИнтервал отсчитывается после завершения предыдущего снимка.\r\nДля быстрых событий используйте память и триггер самого прибора.",AutoSize=true,MaximumSize=new Size(540,55),Margin=new Padding(4,5,0,0)});
        var service=Page("Сервис");var serviceLayout=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=2,ColumnCount=1};
        serviceLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,31));serviceLayout.RowStyles.Add(new RowStyle(SizeType.Percent,100));service.Controls.Add(serviceLayout);
        var serviceButtons=Flow();serviceButtons.Controls.Add(Button("Диагностика…",SaveDiagnostics));
        serviceButtons.Controls.Add(Button("Команда для Codex",()=>
        {
            string command=$"Start-Process -FilePath '{Environment.ProcessPath!.Replace("'","''")}' -ArgumentList @('--screenshot', '\"{Path.Combine(bench.CaptureDirectory,"codex.png")}\"') -Wait";
            Clipboard.SetText(command);bench.Log("Команда для Codex скопирована в буфер.");
        }));serviceLayout.Controls.Add(serviceButtons,0,0);serviceLayout.Controls.Add(journal,0,1);
        controls.Controls.Add(Button("Авто",()=>Run(async()=>{await bench.KeyAsync(17);await Task.Delay(600);await TakeScreen();}),true));
        controls.Controls.Add(Button("Run/Stop",()=>Run(async()=>{await bench.KeyAsync(19);await TakeScreen();}),true));
        controls.Controls.Add(Button("Single",()=>Run(async()=>{await bench.KeyAsync(18);await TakeScreen();}),true));
        controls.Controls.Add(Button("Измерить",()=>Run(async()=>
        {
            var captures=await bench.ReadWavesAsync();measured.Text=captures.Length==0?"Нет новых отсчётов. В STOP используйте снимок экрана.":string.Join("\r\n\r\n",captures.Select(Measurements.Describe));
            tabs.SelectedTab=measurePage;preview.Waves=captures;preview.ShowWaves=true;preview.Invalidate();
        }),true));
        controls.Controls.Add(Button("CSV…",SaveCsv));
        controls.Controls.Add(Button("Экран",()=>Run(async()=>await TakeScreen()),true));
        hints.SetToolTip(controls.Controls[0],"Автоподстройка на самом приборе (клавиша Autoset). Меняет настройки захвата.");
        hints.SetToolTip(controls.Controls[3],"Расчёт Vpp, среднего, RMS и оценки частоты по видимому окну CH1/CH2.");
        bench.Logged+=line=>Ui(()=>{journal.AppendText(line+Environment.NewLine);if(journal.TextLength>100000)journal.Text=string.Join(Environment.NewLine,bench.Journal.TakeLast(300));});
        bench.Changed+=()=>Ui(RefreshUi);
        if(desktop)
        {
            var menu=new ContextMenuStrip();menu.Items.Add("Открыть",null,(_,_)=>ShowWindow());
            menu.Items.Add("Снимок PNG",null,(_,_)=>Run(async()=>await TakeScreen()));
            menu.Items.Add("Папка снимков",null,(_,_)=>OpenFolder());menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход",null,async(_,_)=>await QuitAsync());
            tray=new NotifyIcon{Icon=Icon,Text="Hantek DSO5102P",Visible=true,ContextMenuStrip=menu};tray.DoubleClick+=(_,_)=>ShowWindow();
            bridge=new AgentBridge(bench,()=>Ui(ShowWindow));bridge.Start();
            Shown+=(_,_)=>{timer.Start();Run(async()=>{await bench.ConnectAsync();await TakeScreen();});};
            timer.Tick+=async(_,_)=>await TickAsync();
        }
        FormClosing+=async(_,e)=>
        {
            if(allowClose)return;e.Cancel=true;
            if(e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing){await QuitAsync();return;}
            Hide();
        };
        Resize+=(_,_)=>{if(desktop && WindowState==FormWindowState.Minimized)Hide();};
        RefreshUi();
    }
    TabPage Page(string title)
    {
        var page=new TabPage(title){BackColor=BackColor,ForeColor=ForeColor,Padding=new Padding(4)};tabs.TabPages.Add(page);return page;
    }
    static FlowLayoutPanel Flow()=>new(){Dock=DockStyle.Fill,WrapContents=true,Padding=new Padding(0),Margin=new Padding(0)};
    Button Button(string text,Action action,bool device=false)
    {
        var button=new DarkButton{Text=text,AutoSize=true,Height=26,MinimumSize=new Size(40,26),Padding=new Padding(5,2,5,2),Margin=new Padding(2),FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(36,49,65),ForeColor=Color.White};
        button.Click+=(_,_)=>action();if(device)deviceButtons.Add(button);return button;
    }
    void Ui(Action action)
    {
        if(IsDisposed || quitting || !IsHandleCreated)return;
        if(InvokeRequired)BeginInvoke(action);else action();
    }
    void RefreshUi()
    {
        status.Text=(bench.Connected?"● ":"○ ")+bench.Status+(uiBusy||bench.Busy?" · обмен…":"");
        status.ForeColor=bench.Connected?Color.FromArgb(125,214,169):Color.FromArgb(224,187,117);hints.SetToolTip(status,status.Text);
        foreach(var b in deviceButtons)b.Enabled=!uiBusy&&!bench.Busy&&bench.Connected;
        recordButton.Text=recording?"Остановить":"Начать";
        interval.Enabled=!recording;
        recordInfo.Text=$"{(recording?"Запись включена":"Запись выключена")} · снимков: {recorded}\r\nПапка: {Path.GetFileName(bench.CaptureDirectory.TrimEnd(Path.DirectorySeparatorChar))}";
        hints.SetToolTip(recordInfo,bench.CaptureDirectory);
        if(bench.LastSettings is{} s)
        {
            preview.SideMenu=s["CONTROL-DISP-MENU"]==1;
            string scale(int c){try{return $"CH{c}: {s.VoltsPerDiv(c):G3} В/дел";}catch(IOException){return $"CH{c}: raw";}}
            string tb;try{tb=$"{s.SecondsPerDiv():G3} с/дел";}catch(IOException){tb="оконная развёртка";}
            scales.Text=$"{scale(1)} · {scale(2)} · {tb}";
        }
        if(bench.LastScreen is{} path && File.Exists(path))
        {
            var modified=File.GetLastWriteTimeUtc(path);
            if(loadedPath!=path || loadedWrite!=modified)
            {
                using var source=new Bitmap(path);preview.SetScreen(new Bitmap(source));
                loadedPath=path;loadedWrite=modified;caption.Text=$"PNG 800×480 · {File.GetLastWriteTime(path):HH:mm:ss} · {Path.GetFileName(path)}";hints.SetToolTip(caption,path);
            }
        }
        if(tray!=null)tray.Text=recording?"Hantek • запись снимков включена":bench.Connected?"Hantek • подключён":"Hantek • ожидание USB";
    }
    async void Run(Func<Task> action)
    {
        if(uiBusy||quitting)return;uiBusy=true;RefreshUi();
        try{await action();}catch(Exception ex){bench.Log("Ошибка: "+ex.Message);caption.Text=ex.Message;hints.SetToolTip(caption,ex.Message);}
        finally{uiBusy=false;if(!IsDisposed)RefreshUi();}
    }
    async Task TakeScreen()
    {
        await bench.ScreenshotAsync();preview.ShowWaves=false;RefreshUi();nextLive=DateTime.Now.AddSeconds(2);
    }
    async Task TickAsync()
    {
        if(uiBusy||bench.Busy||quitting)return;
        DateTime now=DateTime.Now;
        if(recording && now>=nextRecord)
        {
            uiBusy=true;RefreshUi();
            try{await TakeScreen();recorded++;}catch(Exception ex){bench.Log("Запись: "+ex.Message);}
            finally{nextRecord=DateTime.Now.AddSeconds((double)interval.Value);uiBusy=false;RefreshUi();}return;
        }
        if(!bench.Connected && now>=nextConnect)
        {
            nextConnect=now.AddSeconds(5);Run(async()=>{await bench.ConnectAsync();if(bench.LastScreen==null)await TakeScreen();});return;
        }
        if(bench.Connected && live.Checked && Visible && now>=nextLive){Run(TakeScreen);return;}
        if(bench.Connected && now>=nextHealth){nextHealth=now.AddSeconds(10);Run(async()=>await bench.ConnectAsync());}
    }
    void ShowWindow(){Show();WindowState=FormWindowState.Normal;Activate();}
    void ChooseFolder()
    {
        using var dialog=new FolderBrowserDialog{Description="Папка снимков осциллографа",SelectedPath=bench.CaptureDirectory};
        if(dialog.ShowDialog(this)==DialogResult.OK){bench.CaptureDirectory=dialog.SelectedPath;RefreshUi();}
    }
    void OpenFolder(){Directory.CreateDirectory(bench.CaptureDirectory);Process.Start(new ProcessStartInfo(bench.CaptureDirectory){UseShellExecute=true});}
    void SaveCsv()
    {
        if(bench.Captures.Length==0){caption.Text="Сначала нажмите «Измерить» для чтения отсчётов.";return;}
        using var dialog=new SaveFileDialog{Filter="CSV|*.csv",FileName="hantek.csv"};
        if(dialog.ShowDialog(this)==DialogResult.OK)try{Workbench.ExportCsv(dialog.FileName,bench.Captures);bench.Log("CSV: "+dialog.FileName);}catch(Exception ex){caption.Text=ex.Message;}
    }
    void SaveDiagnostics()
    {
        using var dialog=new SaveFileDialog{Filter="JSON|*.json",FileName="hantek-diagnostics.json"};
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        try{string[] logs;lock(bench.Journal)logs=bench.Journal.ToArray();File.WriteAllText(dialog.FileName,JsonSerializer.Serialize(new{Time=DateTimeOffset.Now,bench.Status,Devices=Devices.Find(),Settings=bench.LastSettings?.Values,Log=logs},new JsonSerializerOptions{WriteIndented=true}));}
        catch(Exception ex){caption.Text=ex.Message;}
    }
    public async Task VerifyAsync(){await bench.ConnectAsync();await TakeScreen();RefreshUi();}
    public void SavePreview(string path){RefreshUi();using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(Point.Empty,Size));bitmap.Save(path);}
    public async Task QuitAsync()
    {
        if(quitting)return;quitting=true;timer.Stop();recording=false;
        if(bridge!=null)await bridge.DisposeAsync();await bench.DisposeAsync();
        tray?.Dispose();timer.Dispose();hints.Dispose();allowClose=true;Close();
    }
}
public sealed class DarkButton:Button
{
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Enabled?BackColor:Color.FromArgb(25,33,46));using var border=new Pen(Enabled?Color.FromArgb(91,116,145):Color.FromArgb(52,64,81));
        e.Graphics.DrawRectangle(border,0,0,Width-1,Height-1);
        TextRenderer.DrawText(e.Graphics,Text,Font,ClientRectangle,Enabled?ForeColor:Color.FromArgb(138,151,169),TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
        if(Focused)ControlPaint.DrawFocusRectangle(e.Graphics,Rectangle.Inflate(ClientRectangle,-3,-3));
    }
}
public sealed class Preview:Control
{
    Bitmap? screen;
    public Capture[] Waves=[];
    public bool ShowWaves;
    public bool FullScreen;
    public bool SideMenu=true;
    public Preview(){DoubleBuffered=true;BackColor=Color.FromArgb(8,13,20);}
    public void SetScreen(Bitmap image){var old=screen;screen=image;old?.Dispose();Invalidate();}
    protected override void Dispose(bool disposing){if(disposing)screen?.Dispose();base.Dispose(disposing);}
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);var g=e.Graphics;
        if(!ShowWaves && screen!=null)
        {
            if(!FullScreen)
            {
                g.DrawImage(screen,new Rectangle(0,0,Width,Height),new Rectangle(15,28,SideMenu?640:768,426),GraphicsUnit.Pixel);return;
            }
            float scale=Math.Min(Width/800f,Height/480f);float w=800*scale,h=480*scale;
            g.DrawImage(screen,(Width-w)/2,(Height-h)/2,w,h);return;
        }
        var area=new Rectangle(1,18,Math.Max(1,Width-3),Math.Max(1,Height-20));using var grid=new Pen(Color.FromArgb(35,48,65));
        for(int i=0;i<=16;i++)g.DrawLine(grid,area.Left+area.Width*i/16,area.Top,area.Left+area.Width*i/16,area.Bottom);
        for(int i=0;i<=8;i++)g.DrawLine(grid,area.Left,area.Top+area.Height*i/8,area.Right,area.Top+area.Height*i/8);
        g.DrawString(ShowWaves?"CH1 / CH2 · исходные отсчёты, 25 единиц/дел":"Снимок экрана по USB появится после подключения",Font,Brushes.Gray,4,1);
        foreach(var c in ShowWaves?Waves:[])
        {
            if(c.Samples.Length<2)continue;using var pen=new Pen(c.Channel==1?Color.Gold:Color.Turquoise,1.2f);
            var points=c.Samples.Select((b,i)=>new PointF(area.Left+i*area.Width/(float)(c.Samples.Length-1),area.Top+area.Height/2f-unchecked((sbyte)b)*area.Height/200f)).ToArray();
            var saved=g.Save();g.SetClip(area);g.DrawLines(pen,points);g.Restore(saved);
        }
    }
}
