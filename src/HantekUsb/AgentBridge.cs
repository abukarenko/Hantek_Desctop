using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HantekUsb;

public record AgentRequest(string Command, string? Path);
public record AgentResponse(bool Success, string Message, string? File=null)
{
    public int ServerProcessId {get;init;}=Environment.ProcessId;
}
public sealed class AgentBridge : IAsyncDisposable
{
    public const string PipeName="HantekUsb.Workbench.v2";
    readonly Workbench workbench;
    readonly Action show;
    readonly CancellationTokenSource stop=new();
    Task? loop;
    public AgentBridge(Workbench workbench,Action show){this.workbench=workbench;this.show=show;}
    public void Start()=>loop=Task.Run(Listen);
    async Task Listen()
    {
        while(!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe=new NamedPipeServerStream(PipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(90000);
                using var reader=new StreamReader(pipe,Encoding.UTF8,false,1024,true);
                using var writer=new StreamWriter(pipe,new UTF8Encoding(false),1024,true){AutoFlush=true};
                string? line=await reader.ReadLineAsync(timeout.Token);
                AgentResponse response;
                try
                {
                    if(line is null || line.Length>8192)throw new IOException("Неверный запрос.");
                    var request=JsonSerializer.Deserialize<AgentRequest>(line)??throw new IOException("Пустой запрос.");
                    response=await Execute(workbench,request,show);
                }
                catch(Exception ex){response=new(false,ex.Message);}
                await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(),timeout.Token);
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}
            catch(Exception ex){workbench.Log("Связь с Codex: "+ex.Message);}
        }
    }
    public static async Task<AgentResponse?> TryRequest(AgentRequest request,int connectTimeout=1200)
    {
        await using var pipe=new NamedPipeClientStream(".",PipeName,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try{await pipe.ConnectAsync(connectTimeout);}catch(TimeoutException){return null;}
        using var timeout=new CancellationTokenSource(90000);
        using var reader=new StreamReader(pipe,Encoding.UTF8,false,1024,true);
        using var writer=new StreamWriter(pipe,new UTF8Encoding(false),1024,true){AutoFlush=true};
        await writer.WriteLineAsync(JsonSerializer.Serialize(request));
        string? response=await reader.ReadLineAsync(timeout.Token);
        return JsonSerializer.Deserialize<AgentResponse>(response??"")??throw new IOException("Сервис не вернул результат.");
    }
    public static async Task<AgentResponse> Execute(Workbench bench,AgentRequest request,Action? show=null)
    {
        if(request.Command=="show"){show?.Invoke();return new(true,"Окно открыто.");}
        if(request.Path is null || !System.IO.Path.IsPathFullyQualified(request.Path))throw new IOException("Нужен абсолютный путь для результата.");
        if(request.Command=="screenshot")
        {
            if(!request.Path.EndsWith(".png",StringComparison.OrdinalIgnoreCase))throw new IOException("Для снимка укажите файл .png.");
            string path=await bench.ScreenshotAsync(request.Path);return new(true,"Снимок получен с экрана прибора.",path);
        }
        if(request.Command=="capture")
        {
            var captures=await bench.ReadWavesAsync();
            if(captures.Length==0)throw new IOException("Оба канала не вернули новых данных. Используйте снимок экрана.");
            Workbench.ExportCsv(request.Path,captures);return new(true,"Отсчёты сохранены; CH1/CH2 прочитаны последовательно.",request.Path);
        }
        if(request.Command=="status")
        {
            var settings=await bench.ConnectAsync();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(request.Path)!);
            File.WriteAllText(request.Path,JsonSerializer.Serialize(new{Time=DateTimeOffset.Now,bench.Connected,bench.Status,Settings=settings.Values},new JsonSerializerOptions{WriteIndented=true}));
            return new(true,bench.Status,request.Path);
        }
        throw new IOException("Неизвестный запрос. Разрешены screenshot, capture, status, show.");
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();if(loop!=null)try{await loop;}catch(OperationCanceledException){}stop.Dispose();
    }
}
