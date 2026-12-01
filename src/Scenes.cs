using System.Text.Json;

namespace Driftwall;

/// <summary>A layered wallpaper: a stack of images, videos and HTML pages, bottom layer first.</summary>
public sealed class SceneDoc
{
    /// <summary>How strongly layers follow the mouse, 0 to 1.</summary>
    public double Parallax { get; set; } = 0.5;
    public List<SceneLayer> Layers { get; set; } = new();
}

public sealed class SceneLayer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>image (also GIFs), video or web.</summary>
    public string Kind { get; set; } = "image";
    /// <summary>Path inside the wallpaper's folder, forward slashes, e.g. layers/ab12cd34.png.</summary>
    public string File { get; set; } = "";
    public bool Visible { get; set; } = true;
    public double Opacity { get; set; } = 1;
    public string Blend { get; set; } = "normal";
    /// <summary>0 = fixed background, 1 = moves the most with the mouse.</summary>
    public double Depth { get; set; }
    /// <summary>Gentle idle motion, 0 to 1.</summary>
    public double Drift { get; set; }
    public double Scale { get; set; } = 1;
    /// <summary>Offset in percent of the screen.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>cover or contain.</summary>
    public string Fit { get; set; } = "cover";
}

/// <summary>Storage for layered wallpapers: library\&lt;id&gt;\scene.json plus library\&lt;id&gt;\layers\.</summary>
internal static class Scenes
{
    public const string FileName = "scene.json";
    const int MaxLayers = 32;

    static readonly HashSet<string> Kinds = new() { "image", "video", "web" };
    static readonly HashSet<string> Blends = new()
    {
        "normal", "screen", "multiply", "overlay", "lighten", "darken", "soft-light", "hard-light",
        "color-dodge", "color-burn", "difference", "exclusion", "plus-lighter",
    };

    static readonly JsonSerializerOptions Compact = new(Json.Options) { WriteIndented = false };

    public static string Folder(string id) => Path.Combine(AppPaths.Library, id);
    public static string BaseUrl(string id) => $"https://{Hosts.Media}/{Uri.EscapeDataString(id)}/";

    public static SceneDoc Read(string id) =>
        Json.ReadFile<SceneDoc>(Path.Combine(Folder(id), FileName)) ?? new SceneDoc();

    public static WallpaperItem Create(string title)
    {
        var id = LibraryStore.NewId();
        Directory.CreateDirectory(Path.Combine(Folder(id), "layers"));
        Json.WriteFile(Path.Combine(Folder(id), FileName), new SceneDoc());
        return new WallpaperItem
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? "Layered wallpaper" : title.Trim(),
            Type = WallpaperType.Layered,
            Source = FileName,
        };
    }

    /// <summary>Copies a file into the wallpaper's layers folder and describes it as a new layer. Safe off the UI thread.</summary>
    public static SceneLayer ImportLayer(string itemId, string path)
    {
        if (!System.IO.File.Exists(path)) throw new FileNotFoundException("File not found.", path);
        var type = LibraryStore.Classify(path) ?? throw new InvalidOperationException(
            $"{Path.GetFileName(path)} can't be used as a layer.");

        var layerId = Guid.NewGuid().ToString("N")[..8];
        var layersDir = Path.Combine(Folder(itemId), "layers");
        Directory.CreateDirectory(layersDir);
        string rel;

        if (type == WallpaperType.Web)
        {
            var source = Path.GetDirectoryName(path)!;
            var dest = Path.Combine(layersDir, layerId);
            if (LibraryStore.IsBroadUserFolder(source))
            {
                Directory.CreateDirectory(dest);
                System.IO.File.Copy(path, Path.Combine(dest, Path.GetFileName(path)));
            }
            else
            {
                LibraryStore.CheckFolderSize(source);
                LibraryStore.CopyDirectory(source, dest);
            }
            rel = $"layers/{layerId}/{Path.GetFileName(path)}";
        }
        else
        {
            var name = layerId + Path.GetExtension(path).ToLowerInvariant();
            System.IO.File.Copy(path, Path.Combine(layersDir, name));
            rel = "layers/" + name;
        }

        var title = Path.GetFileNameWithoutExtension(path);
        if (type == WallpaperType.Web && title.Equals("index", StringComparison.OrdinalIgnoreCase))
            title = new DirectoryInfo(Path.GetDirectoryName(path)!).Name;

        return new SceneLayer
        {
            Id = layerId,
            Name = LibraryStore.Prettify(title),
            Kind = type switch { WallpaperType.Video => "video", WallpaperType.Web => "web", _ => "image" },
            File = rel,
        };
    }

    /// <summary>Clamps values and drops layers whose files are missing or outside the wallpaper's folder.</summary>
    public static SceneDoc Sanitize(string itemId, SceneDoc doc)
    {
        var root = Path.GetFullPath(Folder(itemId)) + Path.DirectorySeparatorChar;
        var ids = new HashSet<string>();
        var clean = new SceneDoc { Parallax = Clamp(doc.Parallax, 0, 1, 0.5) };

        foreach (var l in doc.Layers ?? new())
        {
            if (clean.Layers.Count >= MaxLayers) break;
            if (string.IsNullOrWhiteSpace(l.File)) continue;
            var full = Path.GetFullPath(Path.Combine(root, l.File.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(full)) continue;

            var id = string.IsNullOrWhiteSpace(l.Id) || !ids.Add(l.Id) ? Guid.NewGuid().ToString("N")[..8] : l.Id;
            ids.Add(id);
            var name = (l.Name ?? "").Trim();
            clean.Layers.Add(new SceneLayer
            {
                Id = id,
                Name = name.Length == 0 ? "Layer" : name.Length > 80 ? name[..80] : name,
                Kind = Kinds.Contains(l.Kind) ? l.Kind : "image",
                File = l.File.Replace('\\', '/'),
                Visible = l.Visible,
                Opacity = Clamp(l.Opacity, 0, 1, 1),
                Blend = Blends.Contains(l.Blend) ? l.Blend : "normal",
                Depth = Clamp(l.Depth, 0, 1, 0),
                Drift = Clamp(l.Drift, 0, 1, 0),
                Scale = Clamp(l.Scale, 0.1, 4, 1),
                X = Clamp(l.X, -100, 100, 0),
                Y = Clamp(l.Y, -100, 100, 0),
                Fit = l.Fit == "contain" ? "contain" : "cover",
            });
        }
        return clean;
    }

    public static void Save(string itemId, SceneDoc doc)
    {
        Json.WriteFile(Path.Combine(Folder(itemId), FileName), doc);
        CollectGarbage(itemId, doc);
    }

    /// <summary>Deletes layer files the scene no longer uses (removed layers, or layers added then discarded).</summary>
    public static void CollectGarbage(string itemId, SceneDoc? doc = null)
    {
        doc ??= Read(itemId);
        var layersDir = Path.Combine(Folder(itemId), "layers");
        if (!Directory.Exists(layersDir)) return;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in doc.Layers)
        {
            var parts = l.File.Split('/');
            if (parts.Length >= 2 && parts[0] == "layers") used.Add(parts[1]);
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(layersDir).ToList())
        {
            if (used.Contains(Path.GetFileName(entry))) continue;
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else System.IO.File.Delete(entry);
            }
            catch (Exception ex)
            {
                Log.Error($"Could not delete unused layer {entry}", ex);
            }
        }
    }

    /// <summary>The player page for a layered wallpaper, with its scene embedded in the URL fragment.</summary>
    public static string PlayerUrl(string itemId)
    {
        var json = JsonSerializer.Serialize(Read(itemId), Compact);
        return $"https://{Hosts.App}/player/scene.html?base={Uri.EscapeDataString(BaseUrl(itemId))}#{Uri.EscapeDataString(json)}";
    }

    /// <summary>thumb.jpg if the wallpaper has one, else its bottom-most visible image layer.</summary>
    public static string? ThumbUrl(string itemId)
    {
        if (System.IO.File.Exists(Path.Combine(Folder(itemId), "thumb.jpg"))) return BaseUrl(itemId) + "thumb.jpg";
        var layer = Read(itemId).Layers.FirstOrDefault(l => l.Visible && l.Kind == "image");
        return layer is null ? null : BaseUrl(itemId) + string.Join('/', layer.File.Split('/').Select(Uri.EscapeDataString));
    }

    static double Clamp(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
}
