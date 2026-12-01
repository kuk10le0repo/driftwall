namespace Driftwall;

public enum WallpaperType { Video, Gif, Image, Web, Url, Layered }

public sealed class WallpaperItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public WallpaperType Type { get; set; }

    /// <summary>For files: path relative to the item's folder (forward slashes). For URLs: the address.</summary>
    public string Source { get; set; } = "";

    public DateTime Added { get; set; } = DateTime.UtcNow;
    public bool BuiltIn { get; set; }
}

/// <summary>Wallpapers live in %LocalAppData%\Driftwall\library\&lt;id&gt;\, indexed by library.json.</summary>
internal sealed class LibraryStore
{
    static readonly string[] VideoExt = { ".mp4", ".webm", ".mov", ".m4v", ".mkv", ".ogv" };
    static readonly string[] ImageExt = { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".avif" };
    static readonly string[] WebExt = { ".html", ".htm" };

    const int MaxWebFolderFiles = 3000;
    const long MaxWebFolderBytes = 1L << 30; // 1 GB

    public List<WallpaperItem> Items { get; private set; } = new();

    public const string FileDialogFilter =
        "Wallpapers|*.mp4;*.webm;*.mov;*.m4v;*.mkv;*.ogv;*.gif;*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.avif;*.html;*.htm|" +
        "Videos|*.mp4;*.webm;*.mov;*.m4v;*.mkv;*.ogv|GIFs and images|*.gif;*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.avif|" +
        "Web wallpapers|*.html;*.htm|All files|*.*";

    /// <summary>Loads the index. Returns true when this is the first run (no index yet).</summary>
    public bool Load()
    {
        var items = Json.ReadFile<List<WallpaperItem>>(AppPaths.LibraryIndex);
        Items = items ?? new List<WallpaperItem>();
        return items is null && !File.Exists(AppPaths.LibraryIndex);
    }

    public void Save() => Json.WriteFile(AppPaths.LibraryIndex, Items);

    public WallpaperItem? Get(string? id) => id is null ? null : Items.FirstOrDefault(i => i.Id == id);

    public static WallpaperType? Classify(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (VideoExt.Contains(ext)) return WallpaperType.Video;
        if (ext == ".gif") return WallpaperType.Gif;
        if (ImageExt.Contains(ext)) return WallpaperType.Image;
        if (WebExt.Contains(ext)) return WallpaperType.Web;
        return null;
    }

    /// <summary>Copies a file (or an HTML wallpaper's folder) into the library. Safe to run off the UI thread.</summary>
    public static WallpaperItem ImportFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("File not found.", path);
        var type = Classify(path) ?? throw new InvalidOperationException(
            $"{Path.GetFileName(path)} isn't a supported wallpaper type.");

        var id = NewId();
        var dest = Path.Combine(AppPaths.Library, id);
        Directory.CreateDirectory(dest);

        try
        {
            string title = Path.GetFileNameWithoutExtension(path);
            string source;

            if (type == WallpaperType.Web)
            {
                var folder = Path.GetDirectoryName(path)!;
                if (IsBroadUserFolder(folder))
                {
                    // Don't copy someone's whole Desktop or Downloads folder; take just the page.
                    File.Copy(path, Path.Combine(dest, Path.GetFileName(path)));
                }
                else
                {
                    CheckFolderSize(folder);
                    CopyDirectory(folder, dest);
                    if (title.Equals("index", StringComparison.OrdinalIgnoreCase))
                        title = new DirectoryInfo(folder).Name;
                }
                source = Path.GetFileName(path);
            }
            else
            {
                source = Path.GetFileName(path);
                File.Copy(path, Path.Combine(dest, source));
            }

            return new WallpaperItem { Id = id, Title = Prettify(title), Type = type, Source = source };
        }
        catch
        {
            TryDelete(dest);
            throw;
        }
    }

    public WallpaperItem AddUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException("Enter a full web address starting with https://");

        var item = new WallpaperItem
        {
            Id = NewId(),
            Title = uri.Host,
            Type = WallpaperType.Url,
            Source = uri.ToString(),
        };
        Items.Add(item);
        Save();
        return item;
    }

    public void Add(WallpaperItem item)
    {
        Items.Add(item);
        Save();
    }

    public void Rename(string id, string title)
    {
        var item = Get(id);
        if (item is null || string.IsNullOrWhiteSpace(title)) return;
        item.Title = title.Trim();
        Save();
    }

    public void Remove(string id)
    {
        var item = Get(id);
        if (item is null) return;
        Items.Remove(item);
        Save();
        if (item.Type == WallpaperType.Url) return;

        // The wallpaper's browser process may hold the file for a moment after its window closes.
        var folder = Path.Combine(AppPaths.Library, id);
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 5 && Directory.Exists(folder); attempt++)
            {
                if (attempt > 0) await Task.Delay(500);
                TryDelete(folder, log: attempt == 4);
            }
        });
    }

    /// <summary>
    /// Copies bundled samples from web\samples into the library: folders with scene.json become
    /// layered wallpapers, folders with index.html become HTML wallpapers. Samples listed in
    /// <paramref name="alreadySeeded"/> are skipped, so ones the user deleted stay deleted.
    /// Returns the ids of every sample found.
    /// </summary>
    public List<string> SeedSamples(ICollection<string> alreadySeeded)
    {
        var found = new List<string>();
        var samples = Path.Combine(AppPaths.Web, "samples");
        if (!Directory.Exists(samples)) return found;

        foreach (var dir in Directory.GetDirectories(samples).OrderBy(d => d))
        {
            bool layered = File.Exists(Path.Combine(dir, Scenes.FileName));
            if (!layered && !File.Exists(Path.Combine(dir, "index.html"))) continue;
            var name = new DirectoryInfo(dir).Name;
            var id = "sample-" + name;
            found.Add(id);
            if (alreadySeeded.Contains(id) || Get(id) is not null) continue;

            CopyDirectory(dir, Path.Combine(AppPaths.Library, id));
            Items.Add(new WallpaperItem
            {
                Id = id,
                Title = Prettify(name),
                Type = layered ? WallpaperType.Layered : WallpaperType.Web,
                Source = layered ? Scenes.FileName : "index.html",
                BuiltIn = true,
            });
        }
        Save();
        return found;
    }

    public static string Url(WallpaperItem item)
    {
        if (item.Type == WallpaperType.Url) return item.Source;
        var path = string.Join('/', item.Source.Split('/').Select(Uri.EscapeDataString));
        return $"https://{Hosts.Media}/{Uri.EscapeDataString(item.Id)}/{path}";
    }

    internal static string NewId() => Guid.NewGuid().ToString("N")[..12];

    internal static string Prettify(string name)
    {
        var s = name.Replace('_', ' ').Replace('-', ' ').Trim();
        return s.Length == 0 ? "Untitled" : char.ToUpperInvariant(s[0]) + s[1..];
    }

    internal static bool IsBroadUserFolder(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar) == full) return true;

        var broad = new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.MyPictures,
        }.Select(f => Environment.GetFolderPath(f)).ToList();
        broad.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));

        return broad.Any(b => !string.IsNullOrEmpty(b) &&
                              string.Equals(Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), full,
                                  StringComparison.OrdinalIgnoreCase));
    }

    internal static void CheckFolderSize(string folder)
    {
        int count = 0;
        long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            count++;
            bytes += new FileInfo(f).Length;
            if (count > MaxWebFolderFiles || bytes > MaxWebFolderBytes)
                throw new InvalidOperationException(
                    "That HTML wallpaper's folder is too large to import. Put the page and its assets in their own folder.");
        }
    }

    internal static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);

        foreach (var dir in Directory.GetDirectories(source))
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            CopyDirectory(dir, Path.Combine(dest, info.Name));
        }
    }

    internal static void TryDelete(string dir, bool log = true)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            if (log) Log.Error($"Could not delete {dir}", ex);
        }
    }
}

public sealed class AppSettings
{
    public bool SameOnAll { get; set; } = true;
    public string? AllId { get; set; }
    public Dictionary<string, string> Assignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool PauseOnFullscreen { get; set; } = true;
    public bool PauseOnMaximized { get; set; }
    public bool PauseOnBattery { get; set; } = true;
    public bool PauseOnLock { get; set; } = true;

    public bool Muted { get; set; } = true;
    public int Volume { get; set; } = 50;

    /// <summary>cover (fill and crop), contain (fit with bars) or fill (stretch).</summary>
    public string Fit { get; set; } = "cover";

    public bool StartWithWindows { get; set; }

    /// <summary>Crossfade length when the wallpaper changes, in seconds. 0 switches instantly.</summary>
    public double TransitionSeconds { get; set; } = 2.5;

    /// <summary>Time-of-day schedules, keyed by "all" or a display's device name.</summary>
    public Dictionary<string, Schedule> Schedules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bundled samples already copied into the library once (null on settings from v0.1).</summary>
    public List<string>? SeededSamples { get; set; }

    public static AppSettings Load()
    {
        var s = Json.ReadFile<AppSettings>(AppPaths.Settings) ?? new AppSettings();
        s.Assignments = new Dictionary<string, string>(s.Assignments ?? new(), StringComparer.OrdinalIgnoreCase);
        s.Schedules = new Dictionary<string, Schedule>(s.Schedules ?? new(), StringComparer.OrdinalIgnoreCase);
        return s;
    }

    /// <summary>The schedule in charge of a display right now, if any: its own, else the all-displays one.</summary>
    public Schedule? ScheduleFor(string deviceName)
    {
        if (Schedules.TryGetValue(deviceName, out var own) && own.IsActive) return own;
        if (Schedules.TryGetValue("all", out var all) && all.IsActive) return all;
        return null;
    }

    /// <summary>What a display should show at <paramref name="now"/>, taking schedules into account.</summary>
    public string? ResolveItem(string deviceName, DateTime now, Func<string, bool> exists)
    {
        var scheduled = ScheduleFor(deviceName)?.SlotAt(now, exists);
        return scheduled?.ItemId ?? ItemFor(deviceName);
    }

    public void Save()
    {
        try
        {
            Json.WriteFile(AppPaths.Settings, this);
        }
        catch (Exception ex)
        {
            Log.Error("Save settings", ex);
        }
    }

    public string? ItemFor(string deviceName) =>
        SameOnAll ? AllId : Assignments.TryGetValue(deviceName, out var id) ? id : null;

    /// <summary>Switches from "same everywhere" to per-display, keeping what each display shows now.</summary>
    public void SplitPerDisplay(IEnumerable<string> deviceNames)
    {
        if (!SameOnAll) return;
        Assignments.Clear();
        if (AllId is not null)
            foreach (var d in deviceNames) Assignments[d] = AllId;
        SameOnAll = false;
    }

    public bool Uses(string id) =>
        AllId == id || Assignments.ContainsValue(id) || Schedules.Values.Any(s => s.Slots.Any(x => x.ItemId == id));

    public void Forget(string id)
    {
        if (AllId == id) AllId = null;
        foreach (var key in Assignments.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
            Assignments.Remove(key);
        foreach (var schedule in Schedules.Values)
            schedule.Slots.RemoveAll(x => x.ItemId == id);
    }
}

public sealed class Schedule
{
    public bool Enabled { get; set; }
    public List<ScheduleSlot> Slots { get; set; } = new();

    public bool IsActive => Enabled && Slots.Count > 0;

    /// <summary>The latest slot that has started by <paramref name="now"/>; before the first slot, yesterday's last one.</summary>
    public ScheduleSlot? SlotAt(DateTime now, Func<string, bool> exists)
    {
        var valid = Slots.Where(s => s.Minutes >= 0 && exists(s.ItemId)).OrderBy(s => s.Minutes).ToList();
        if (valid.Count == 0) return null;
        int minute = now.Hour * 60 + now.Minute;
        return valid.LastOrDefault(s => s.Minutes <= minute) ?? valid[^1];
    }
}

public sealed class ScheduleSlot
{
    /// <summary>Start time as "HH:mm", local time.</summary>
    public string Time { get; set; } = "08:00";
    public string ItemId { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public int Minutes =>
        TimeOnly.TryParseExact(Time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t.Hour * 60 + t.Minute : -1;
}
