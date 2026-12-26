// MobileServer.cs: control TextToImage.cs from your phone.
// Put it next to TextToImage.cs and run:  dotnet run MobileServer.cs
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;

if (!File.Exists("TextToImage.cs")) { Console.WriteLine("Run this from the folder that has TextToImage.cs."); return; }

// The sync key is all the phone needs. It never leaves your two devices.
const string Chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
string key = File.Exists("mobile-key.txt") ? File.ReadAllText("mobile-key.txt").Trim() : "";
if (key.Length != 20 || key.Any(c => !Chars.Contains(c)))
    File.WriteAllText("mobile-key.txt", key = RandomNumberGenerator.GetString(Chars, 20));
byte[] Hash(string purpose) => SHA256.HashData(Encoding.UTF8.GetBytes($"darkroom/{purpose}/{key}"));
string topic = "darkroom-" + Convert.ToHexString(Hash("topic"))[..40].ToLower();
byte[] secret = Hash("aes");
string token = Convert.ToHexString(Hash("api")).ToLower();
Process? tunnel = null;
// Pictures wait here only until the phone has them.
string temp = Path.GetFullPath("phone-temp");
void EmptyTemp()
{
    Directory.CreateDirectory(temp);
    foreach (string f in Directory.GetFiles(temp))
        try { File.Delete(f); } catch (IOException) { }
}
EmptyTemp();
Process? proc = null;
var log = new StringBuilder();
string tail = "";            // end of normal output, used to spot questions
object gate = new();
string hub = Path.Combine("models", "hub"), xet = Path.Combine("models", "xet");

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddCors();
var app = builder.Build();
app.UseCors(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
app.Use(async (c, next) =>
{
    string given = c.Request.Headers["X-Key"].FirstOrDefault() ?? c.Request.Query["k"].ToString();
    if (c.Request.Method != "OPTIONS" && given != token) { c.Response.StatusCode = 401; return; }
    await next();
});

bool Running() => proc is { HasExited: false };

app.MapGet("/api/state", () =>
{
    lock (gate)
    {
        bool asking = Running() && (tail.EndsWith(": ") || tail.EndsWith("? "));
        var images = new DirectoryInfo(temp).GetFiles("*.png").Select(f => f.Name).Order().ToArray();
        return new { running = Running(), question = asking ? tail.Split('\n')[^1] : "", log = log.ToString(), images };
    }
});

app.MapPost("/api/send", (Msg m) =>
{
    string text = (m.Value ?? "").ReplaceLineEndings(" ").Trim();
    if (text.Length == 0) return Results.BadRequest();
    lock (gate)
    {
        if (!Running())
        {
            log.Clear();
            var info = new ProcessStartInfo("dotnet", ["run", "TextToImage.cs"])
            {
                RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false), RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            info.Environment["PYTHONUNBUFFERED"] = "1";
            info.Environment["PYTHONUTF8"] = "1";
            info.Environment["DARKROOM_FOLDER"] = temp;
            proc = Process.Start(info)!;
            _ = Pump(proc.StandardOutput, true);
            _ = Pump(proc.StandardError, false);
        }
        if (text.StartsWith("{"))
        {
            EmptyTemp();
            // Tells a generation that is still running to make way for this one.
            var id = Regex.Match(text, "\"id\":(\\d+)");
            if (id.Success) File.WriteAllText(Path.Combine(temp, "cancel"), id.Groups[1].Value);
        }
        tail = "";
        log.Append(text.StartsWith("hf_") ? "(token sent)" : text).Append('\n');
        proc!.StandardInput.WriteLine(text);
        proc.StandardInput.Flush();
    }
    return Results.Ok();
});

app.MapPost("/api/stop", () => { if (Running()) proc!.Kill(entireProcessTree: true); return Results.Ok(); });

app.MapPost("/api/shutdown", () =>
{
    Console.WriteLine("Stopped from the phone.");
    _ = Task.Delay(500).ContinueWith(_ => app.Lifetime.StopApplication());
    return Results.Ok();
});

app.MapGet("/img/{name}", (string name) =>
{
    string path = Path.GetFullPath(Path.Combine(temp, Path.GetFileName(name)));
    return name.EndsWith(".png") && File.Exists(path) ? Results.File(path, "image/png") : Results.NotFound();
});

app.MapPost("/api/received", (Msg m) =>
{
    try { File.Delete(Path.Combine(temp, Path.GetFileName(m.Value ?? ""))); } catch (IOException) { }
    return Results.Ok();
});

IEnumerable<DirectoryInfo> Models() =>
    (Directory.Exists(hub) ? new DirectoryInfo(hub).GetDirectories("models--*") : [])
    .Concat(Directory.Exists(xet) ? [new DirectoryInfo(xet)] : []);

app.MapGet("/api/models", () => Models().Where(d => d.Name != "xet").Select(d => new
{
    id = d.Name,
    name = d.Name == "xet" ? "Temporary download cache" : d.Name["models--".Length..].Replace("--", "/"),
    gb = d.EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.LinkTarget == null)
          .Sum(f => f.Length) / 1073741824.0,
}).ToArray());

app.MapPost("/api/delete", (Msg m) =>
{
    var dir = Models().FirstOrDefault(d => d.Name == m.Value);
    if (Running() || dir == null) return Results.Conflict();
    dir.Delete(recursive: true);
    return Results.Ok();
});

async Task Pump(StreamReader reader, bool normal)
{
    var buffer = new char[1024];
    bool cr = false;
    int n;
    while ((n = await reader.ReadAsync(buffer)) > 0)
        lock (gate)
        {
            foreach (char ch in buffer.AsSpan(0, n))
            {
                // A lone \r means "redraw this line" (progress bars).
                if (cr && ch != '\n') log.Length = log.ToString().LastIndexOf('\n') + 1;
                cr = ch == '\r';
                if (!cr) log.Append(ch);
            }
            if (log.Length > 20000) log.Remove(0, log.Length - 20000);
            if (normal)
            {
                tail += new string(buffer, 0, n).Replace("\r", "");
                if (tail.Length > 300) tail = tail[^300..];
            }
        }
}

string cloudflared = await GetCloudflared();
app.Lifetime.ApplicationStopping.Register(() => { if (Running()) proc!.Kill(entireProcessTree: true); EmptyTemp(); if (tunnel is { HasExited: false }) tunnel.Kill(); });
_ = Announce();
Console.WriteLine($"\nYour sync key: {string.Join('-', key.Chunk(4).Select(c => new string(c)))}\nType it on your phone once. Keep this window open.");
app.Run("http://localhost:5123");

// Downloads Cloudflare's tunnel program into ./tools if it isn't there yet.
static async Task<string> GetCloudflared()
{
    bool windows = OperatingSystem.IsWindows(), mac = OperatingSystem.IsMacOS();
    string exe = Path.GetFullPath(Path.Combine("tools", windows ? "cloudflared.exe" : "cloudflared"));
    if (File.Exists(exe)) return exe;
    string cpu = RuntimeInformation.OSArchitecture == Architecture.Arm64 && !windows ? "arm64" : "amd64";
    string asset = windows ? $"cloudflared-windows-{cpu}.exe" : mac ? $"cloudflared-darwin-{cpu}.tgz" : $"cloudflared-linux-{cpu}";
    Console.WriteLine("Downloading the tunnel program (cloudflared)...");
    Directory.CreateDirectory("tools");
    using var http = new HttpClient();
    byte[] data = await http.GetByteArrayAsync($"https://github.com/cloudflare/cloudflared/releases/latest/download/{asset}");
    if (mac)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, "tools", overwriteFiles: true);
    }
    else File.WriteAllBytes(exe, data);
    if (!windows) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return exe;
}

// Opens the tunnel and leaves its current address, encrypted, in a mailbox on ntfy.envs.net.
async Task Announce()
{
    using var http = new HttpClient();
    string url = "";
    while (true)
    {
        if (tunnel is null or { HasExited: true })
        {
            url = "";
            var info = new ProcessStartInfo(cloudflared, ["tunnel", "--url", "http://localhost:5123"])
                { RedirectStandardError = true, RedirectStandardOutput = true };
            tunnel = Process.Start(info)!;
            DataReceivedEventHandler find = (_, e) =>
            {
                var match = Regex.Match(e.Data ?? "", @"https://[a-z0-9]+(-[a-z0-9]+)+\.trycloudflare\.com");
                if (match.Success) url = match.Value;
            };
            tunnel.ErrorDataReceived += find;
            tunnel.OutputDataReceived += find;
            tunnel.BeginErrorReadLine();
            tunnel.BeginOutputReadLine();
            for (int i = 0; i < 60 && url == ""; i++) await Task.Delay(1000);
        }
        bool sent = false;
        if (url != "")
            try
            {
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new { u = url });
                byte[] iv = RandomNumberGenerator.GetBytes(12), sealedText = new byte[plain.Length], tag = new byte[16];
                using var aes = new AesGcm(secret, 16);
                aes.Encrypt(iv, plain, sealedText, tag);
                string body = Convert.ToBase64String([.. iv, .. sealedText, .. tag]);
                var reply = await http.PostAsync("https://ntfy.envs.net/" + topic, new StringContent(body));
                sent = reply.IsSuccessStatusCode;
                if (sent) Console.WriteLine($"[{DateTime.Now:t}] Phone can connect.");
            }
            catch (HttpRequestException ex) { Console.WriteLine("Couldn't reach ntfy.envs.net: " + ex.Message); }
        await Task.Delay(TimeSpan.FromMinutes(sent ? 10 : 1));
    }
}

record Msg(string? Value);
