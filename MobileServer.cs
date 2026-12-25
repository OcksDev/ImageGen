// MobileServer.cs: control TextToImage.cs from your phone.
// Put it next to TextToImage.cs and run:  dotnet run MobileServer.cs
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

if (!File.Exists("TextToImage.cs")) { Console.WriteLine("Run this from the folder that has TextToImage.cs."); return; }

if (!File.Exists("mobile-key.txt"))
    File.WriteAllText("mobile-key.txt", Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLower());
string key = File.ReadAllText("mobile-key.txt").Trim();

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
    if (c.Request.Method != "OPTIONS" && given != key) { c.Response.StatusCode = 401; return; }
    await next();
});

bool Running() => proc is { HasExited: false };

app.MapGet("/api/state", () =>
{
    lock (gate)
    {
        bool asking = Running() && (tail.EndsWith(": ") || tail.EndsWith("? "));
        var images = Directory.Exists("outputs")
            ? new DirectoryInfo("outputs").GetFiles("*.png").OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(60).Select(f => f.Name).ToArray()
            : [];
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
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            info.Environment["PYTHONUNBUFFERED"] = "1";
            info.Environment["PYTHONUTF8"] = "1";
            proc = Process.Start(info)!;
            _ = Pump(proc.StandardOutput, true);
            _ = Pump(proc.StandardError, false);
        }
        tail = "";
        log.Append(text.StartsWith("hf_") ? "(token sent)" : text).Append('\n');
        proc!.StandardInput.WriteLine(text);
        proc.StandardInput.Flush();
    }
    return Results.Ok();
});

app.MapPost("/api/stop", () => { if (Running()) proc!.Kill(entireProcessTree: true); return Results.Ok(); });

app.MapGet("/img/{name}", (string name) =>
{
    string path = Path.GetFullPath(Path.Combine("outputs", Path.GetFileName(name)));
    return name.EndsWith(".png") && File.Exists(path) ? Results.File(path, "image/png") : Results.NotFound();
});

IEnumerable<DirectoryInfo> Models() =>
    (Directory.Exists(hub) ? new DirectoryInfo(hub).GetDirectories("models--*") : [])
    .Concat(Directory.Exists(xet) ? [new DirectoryInfo(xet)] : []);

app.MapGet("/api/models", () => Models().Select(d => new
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
            if (log.Length > 6000) log.Remove(0, log.Length - 6000);
            if (normal)
            {
                tail += new string(buffer, 0, n).Replace("\r", "");
                if (tail.Length > 300) tail = tail[^300..];
            }
        }
}

Console.WriteLine($"\nYour key: {key}\nListening on http://localhost:5123 (keep this window open)");
app.Run("http://localhost:5123");

record Msg(string? Value);
