// ModelManager.cs: see and remove the models downloaded by TextToImage.cs.
// Put it in the same folder and run:  dotnet run ModelManager.cs

#:property PublishAot=false

string hub = Path.GetFullPath(Path.Combine("models", "hub"));

while (true)
{
    var items = FindModels();
    if (items.Count == 0)
    {
        Console.WriteLine("No models found. Run this from the folder that has TextToImage.cs.");
        return;
    }

    Console.WriteLine();
    for (int i = 0; i < items.Count; i++)
        Console.WriteLine($"{i + 1,3}. {Size(items[i].Bytes),10}  {items[i].Name}");
    Console.WriteLine($"     {Size(items.Sum(m => m.Bytes)),10}  total");

    Console.Write("\nNumber(s) to delete (e.g. 2 or 1,3), or Enter to quit: ");
    string answer = Console.ReadLine()?.Trim() ?? "";
    if (answer.Length == 0) return;

    var picks = new List<(string Name, string Path, long Bytes)>();
    bool valid = true;
    foreach (string part in answer.Split(',', StringSplitOptions.RemoveEmptyEntries))
    {
        if (int.TryParse(part.Trim(), out int n) && n >= 1 && n <= items.Count)
            picks.Add(items[n - 1]);
        else valid = false;
    }
    if (!valid || picks.Count == 0)
    {
        Console.WriteLine("Please use numbers from the list.");
        continue;
    }
    picks = picks.Distinct().ToList();

    Console.WriteLine("\nThis will permanently delete:");
    foreach (var m in picks) Console.WriteLine($"  {m.Name} ({Size(m.Bytes)})");
    Console.Write("Type yes to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("Nothing deleted.");
        continue;
    }

    foreach (var m in picks)
    {
        try
        {
            if (Directory.Exists(m.Path)) Directory.Delete(m.Path, recursive: true);
            else File.Delete(m.Path);
            Console.WriteLine($"Deleted {m.Name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Couldn't delete {m.Name}: {ex.Message}");
            Console.WriteLine("Close TextToImage.cs if it's running, then try again.");
        }
    }
}

List<(string Name, string Path, long Bytes)> FindModels()
{
    var list = new List<(string Name, string Path, long Bytes)>();

    // Hugging Face downloads: models/hub/models--owner--name
    if (Directory.Exists(hub))
        foreach (string dir in Directory.GetDirectories(hub, "models--*"))
        {
            string name = System.IO.Path.GetFileName(dir)["models--".Length..].Replace("--", "/");
            list.Add((name, dir, FolderSize(dir)));
        }

    // Download cache shared by all models. Safe to delete.
    string xet = System.IO.Path.GetFullPath(System.IO.Path.Combine("models", "xet"));
    if (Directory.Exists(xet))
        list.Add(("(temporary download cache)", xet, FolderSize(xet)));

    // Loose files left over from the earlier Civitai version of the script.
    foreach (string folder in new[] { "models", "loras" })
        if (Directory.Exists(folder))
            foreach (string f in Directory.GetFiles(folder))
                if (System.IO.Path.GetExtension(f).ToLower() is ".safetensors" or ".gguf" or ".part")
                    list.Add(($"{folder}/{System.IO.Path.GetFileName(f)}",
                              System.IO.Path.GetFullPath(f), new FileInfo(f).Length));

    return list.OrderByDescending(m => m.Bytes).ToList();
}

// Shortcuts (symlinks) are skipped so the same file isn't counted twice.
static long FolderSize(string dir) =>
    new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)
        .Where(f => f.LinkTarget == null)
        .Sum(f => f.Length);

static string Size(long bytes) => bytes >= 1L << 30
    ? $"{bytes / (double)(1L << 30):0.0} GB"
    : $"{bytes / (double)(1L << 20):0.0} MB";
