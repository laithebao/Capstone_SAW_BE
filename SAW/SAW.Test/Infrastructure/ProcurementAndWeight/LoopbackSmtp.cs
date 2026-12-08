using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

// This exists only in the test assembly. Production uses the actual SmtpEmailSender over TCP.
// Captured messages stay in memory; OTPs are never printed or written to evidence artifacts.
internal sealed class LoopbackSmtp : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly List<Task> clients = [];
    public Action<string,string>? Received { get; set; }
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public LoopbackSmtp(){listener.Start();loop=ListenAsync();}
    private async Task ListenAsync()
    {
        try { while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);clients.Add(HandleAsync(client));} }
        catch(OperationCanceledException){}catch(SocketException)when(stop.IsCancellationRequested){}
    }
    private async Task HandleAsync(TcpClient client)
    {
        using(client) {
            using var reader=new StreamReader(client.GetStream(),Encoding.UTF8);
            using var writer=new StreamWriter(client.GetStream(),new UTF8Encoding(false)){NewLine="\r\n",AutoFlush=true};
            await writer.WriteLineAsync("220 localhost isolated SAW SMTP");var recipient="";
            try { while(await reader.ReadLineAsync(stop.Token) is { } line){
                var command=line.ToUpperInvariant();
                if(command.StartsWith("EHLO")){await writer.WriteLineAsync("250-localhost\r\n250 8BITMIME");continue;}
                if(command.StartsWith("QUIT")){await writer.WriteLineAsync("221 Bye");break;}
                if(command.StartsWith("RCPT TO:"))recipient=line[(line.IndexOf(':')+1)..].Trim().Trim('<','>');
                if(command=="DATA") {
                    await writer.WriteLineAsync("354 End with dot");var message=new StringBuilder();
                    while(await reader.ReadLineAsync(stop.Token) is { } part && part!=".")message.Append(part.StartsWith("..")?part[1..]:part).Append("\r\n");
                    var raw=message.ToString();var separator=raw.IndexOf("\r\n\r\n",StringComparison.Ordinal);var body=separator<0?raw:raw[(separator+4)..];
                    var headers=separator<0?"":raw[..separator];
                    if(headers.Contains("Content-Transfer-Encoding: base64",StringComparison.OrdinalIgnoreCase))body=Encoding.UTF8.GetString(Convert.FromBase64String(body));
                    else if(headers.Contains("quoted-printable",StringComparison.OrdinalIgnoreCase)){
                        body=body.Replace("=\r\n","");var buffer=new List<byte>();for(var i=0;i<body.Length;i++){
                            if(body[i]=='='&&i+2<body.Length&&byte.TryParse(body.AsSpan(i+1,2),System.Globalization.NumberStyles.HexNumber,null,out var value)){buffer.Add(value);i+=2;}
                            else buffer.Add((byte)body[i]);
                        }body=Encoding.UTF8.GetString(buffer.ToArray());
                    }
                    Received?.Invoke(recipient,body);await writer.WriteLineAsync("250 Accepted");continue;
                }
                await writer.WriteLineAsync("250 OK");
            }}catch(OperationCanceledException){}catch(IOException)when(stop.IsCancellationRequested){}
        }
    }
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;await Task.WhenAll(clients);stop.Dispose();}
}
