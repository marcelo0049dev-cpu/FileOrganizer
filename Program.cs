using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;

// File organizer for Arch Linux (English home folders).
//
// Usage:
//   dotnet run -- [only <formats> | except <formats>] [--apply] [-r]
//
//   <formats> is a single extension (pdf, .pdf, *.pdf) or a list like '{*.jpg, *.exe}'.
//   No filter     -> all default categories are organized.
//   only ...      -> ONLY the listed formats are organized, everything else is ignored.
//   except ...    -> default behavior, but the listed formats are ignored.

record Category(string Name, string[] Extensions, string Target);

sealed class Stats
{
    public int Moved;
    public int AlreadyInPlace;
    public int Errors;
    public int Inaccessible;
}

static class Program
{
    static readonly CancellationTokenSource Cts = new();
    static readonly Regex ValidExtension = new("^[a-z0-9_+-]+$", RegexOptions.Compiled);

    static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("\nInterrupted by user.");
            return 130;
        }
        catch (Exception ex)
        {
            // Last line of defense: never crash with a raw stack trace.
            Console.Error.WriteLine($"Unexpected fatal error: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static int Run(string[] args)
    {
        // Allow a clean stop with Ctrl+C.
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Cts.Cancel();
        };

        // ---------- Argument parsing ----------
        bool apply = false;
        bool recursive = false;
        string? mode = null; // null, "only" or "except"
        var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            switch (arg.ToLowerInvariant())
            {
                case "--apply":
                    apply = true;
                    break;

                case "-r":
                case "--recursive":
                    recursive = true;
                    break;

                case "help":
                case "-h":
                case "--help":
                    PrintHelp();
                    return 0;

                case "only":
                case "--only":
                case "except":
                case "--except":
                {
                    string newMode = arg.TrimStart('-').ToLowerInvariant();

                    if (mode is not null)
                    {
                        Console.Error.WriteLine("Error: use either 'only' or 'except', and only once.\n");
                        PrintHelp();
                        return 2;
                    }
                    mode = newMode;

                    // Everything up to the next flag belongs to the format list.
                    // This also copes with shells that split '{*.jpg, *.exe}' into several arguments.
                    var parts = new List<string>();
                    while (i + 1 < args.Length && !IsFlag(args[i + 1]))
                        parts.Add(args[++i]);

                    if (!TryParseExtensions(string.Join(" ", parts), filter, out string? error))
                    {
                        Console.Error.WriteLine($"Error: {error}\n");
                        PrintHelp();
                        return 2;
                    }
                    break;
                }

                default:
                    Console.Error.WriteLine($"Error: unknown option '{arg}'.\n");
                    PrintHelp();
                    return 2;
            }
        }

        // ---------- Environment ----------
        string? home = ResolveHome();
        if (home is null)
        {
            Console.Error.WriteLine("Error: could not determine or access your home directory.");
            return 1;
        }

        var xdg = LoadXdgDirs(home);
        string videos = ResolveDir(xdg, "VIDEOS", home, "Videos");
        string music = ResolveDir(xdg, "MUSIC", home, "Music");
        string pictures = ResolveDir(xdg, "PICTURES", home, "Pictures");
        string docs = ResolveDir(xdg, "DOCUMENTS", home, "Documents");
        string downloads = ResolveDir(xdg, "DOWNLOAD", home, "Downloads");

        // Categories organized when no filter is given (or with 'except').
        var defaultCategories = new List<Category>
        {
            new("Videos",      new[] { "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "3gp" }, videos),
            new("Audio",       new[] { "mp3", "wav", "flac", "ogg", "oga", "m4a", "aac", "opus", "wma", "aiff", "mid" }, music),
            new("PDF",         new[] { "pdf" },                                                                         Path.Combine(docs, "pdf")),
            new("Word",        new[] { "doc", "docx", "dot", "dotx", "odt", "rtf" },                                    Path.Combine(docs, "word")),
            new("Excel",       new[] { "xls", "xlsx", "xlsm", "ods", "csv" },                                           Path.Combine(docs, "excel")),
            new("PowerPoint",  new[] { "ppt", "pptx", "pps", "ppsx", "odp" },                                           Path.Combine(docs, "powerpoint")),
            new("Executables", new[] { "exe", "msi", "appimage", "run" },                                               Path.Combine(downloads, "executables")),
            new("Torrents",    new[] { "torrent" },                                                                     Path.Combine(downloads, "torrents")),
        };

        // Extra categories: only used when a format is explicitly requested with 'only'.
        var extraCategories = new List<Category>
        {
            new("Images",   new[] { "jpg", "jpeg", "png", "gif", "bmp", "webp", "svg", "tiff", "heic", "ico" }, pictures),
            new("Archives", new[] { "zip", "rar", "7z", "tar", "gz", "xz", "zst", "bz2" },                       Path.Combine(downloads, "archives")),
        };

        var allCategories = defaultCategories.Concat(extraCategories).ToList();
        var fallbackCategories = new List<Category>(); // formats with no known category go to ~/Downloads/<ext>

        // Lookup: extension -> category (case-insensitive), already filtered by the chosen mode.
        var byExt = new Dictionary<string, Category>(StringComparer.OrdinalIgnoreCase);

        if (mode == "only")
        {
            foreach (var ext in filter)
            {
                var cat = allCategories.FirstOrDefault(c => c.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase));
                if (cat is null)
                {
                    cat = new Category(ext.ToUpperInvariant(), new[] { ext }, Path.Combine(downloads, ext));
                    fallbackCategories.Add(cat);
                }
                byExt[ext] = cat;
            }
        }
        else
        {
            foreach (var c in defaultCategories)
                foreach (var e in c.Extensions)
                    if (mode != "except" || !filter.Contains(e))
                        byExt[e] = c;
        }

        if (byExt.Count == 0)
        {
            Console.WriteLine("Nothing to do: the filter leaves no formats to organize.");
            return 0;
        }

        // Destination folders are never descended into when recursing.
        var targetDirs = allCategories.Concat(fallbackCategories)
            .Select(c => Path.GetFullPath(c.Target))
            .ToHashSet(StringComparer.Ordinal);

        // ---------- Header ----------
        Console.WriteLine(apply
            ? "== REAL RUN: files will be moved =="
            : "== DRY RUN: nothing will be moved (use --apply to move files) ==");
        Console.WriteLine($"Home: {home}");
        Console.WriteLine(mode switch
        {
            "only"   => $"Filter: only [{string.Join(", ", filter.OrderBy(x => x))}]",
            "except" => $"Filter: all default formats except [{string.Join(", ", filter.OrderBy(x => x))}]",
            _        => "Filter: none (all default formats)",
        });
        Console.WriteLine();

        var stats = new Stats();

        // Work queue of directories to scan (no recursion, so deep trees cannot overflow the stack).
        var pending = new Queue<string>();

        try
        {
            foreach (var dir in Directory.GetDirectories(home))
            {
                if (IsHidden(dir) || IsSymlink(dir)) continue;
                pending.Enqueue(dir);
            }
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            Console.Error.WriteLine($"Error: cannot list directories in {home}: {ex.Message}");
            return 1;
        }

        while (pending.Count > 0)
        {
            Cts.Token.ThrowIfCancellationRequested();
            string dir = pending.Dequeue();

            ProcessDirectory(dir, byExt, apply, stats);

            if (!recursive) continue;

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    if (IsHidden(sub) || IsSymlink(sub)) continue;
                    if (targetDirs.Contains(Path.GetFullPath(sub))) continue; // do not reprocess destinations
                    pending.Enqueue(sub);
                }
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                Console.Error.WriteLine($"[skipped] Cannot list subfolders of {dir}: {ex.Message}");
                stats.Inaccessible++;
            }
        }

        Console.WriteLine(
            $"\nDone: {stats.Moved} {(apply ? "moved" : "would be moved")}, " +
            $"{stats.AlreadyInPlace} already in place, " +
            $"{stats.Inaccessible} inaccessible folders, " +
            $"{stats.Errors} errors.");

        return stats.Errors == 0 ? 0 : 1;
    }

    // ---------- Argument helpers ----------

    static bool IsFlag(string arg) => arg.ToLowerInvariant() is
        "--apply" or "-r" or "--recursive" or "-h" or "--help" or "help" or
        "only" or "--only" or "except" or "--except";

    // Accepts: pdf | .pdf | *.pdf | {*.jpg, *.exe} | {jpg,exe} | jpg exe
    static bool TryParseExtensions(string spec, HashSet<string> result, out string? error)
    {
        error = null;

        var tokens = spec
            .Replace("{", " ")
            .Replace("}", " ")
            .Split(new[] { ',', ' ', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length == 0)
        {
            error = "no formats given. Example: only pdf   or   except '{*.jpg, *.exe}'";
            return false;
        }

        foreach (var raw in tokens)
        {
            string ext = raw.Trim().ToLowerInvariant();

            if (ext.StartsWith("*.")) ext = ext[2..];
            else if (ext.StartsWith('.')) ext = ext[1..];
            else if (ext.StartsWith('*')) ext = ext[1..];

            if (!ValidExtension.IsMatch(ext))
            {
                error = $"invalid format '{raw}'. If you used a wildcard such as *.jpg, " +
                        "wrap the list in quotes so the shell does not expand it: only '{*.jpg, *.exe}'";
                return false;
            }

            result.Add(ext);
        }

        return true;
    }

    // ---------- Core logic ----------

    static void ProcessDirectory(string dir, Dictionary<string, Category> byExt, bool apply, Stats stats)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(dir);
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            Console.Error.WriteLine($"[skipped] Cannot read folder {dir}: {ex.Message}");
            stats.Inaccessible++;
            return;
        }

        string fullDir = Path.GetFullPath(dir);

        foreach (var file in files)
        {
            Cts.Token.ThrowIfCancellationRequested();

            string name = Path.GetFileName(file);
            if (name.StartsWith('.')) continue;   // ignore hidden files
            if (IsSymlink(file)) continue;        // ignore symbolic links

            string ext = Path.GetExtension(name).TrimStart('.');
            if (ext.Length == 0 || !byExt.TryGetValue(ext, out var cat)) continue;

            string targetDir = Path.GetFullPath(cat.Target);

            // Already inside the destination folder (or one of its subfolders): leave it alone.
            if (IsSameOrInside(fullDir, targetDir))
            {
                stats.AlreadyInPlace++;
                continue;
            }

            try
            {
                Console.WriteLine($"[{cat.Name}] {name}\n        from: {fullDir}\n        to:   {targetDir}");

                if (apply)
                {
                    Directory.CreateDirectory(targetDir); // creates missing folders (and parents)
                    MoveWithoutOverwriting(file, targetDir, name);
                }

                stats.Moved++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsFileSystemException(ex))
            {
                Console.Error.WriteLine($"   ERROR moving \"{name}\": {Describe(ex)}");
                stats.Errors++;
            }
        }
    }

    // Moves a file to targetDir without ever overwriting an existing file.
    // If the name is taken (even by a file that appears at the last moment), it retries with "name (1).ext", etc.
    static void MoveWithoutOverwriting(string source, string targetDir, string name)
    {
        const int maxAttempts = 50;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            string dest = UniquePath(Path.Combine(targetDir, name));
            try
            {
                File.Move(source, dest, overwrite: false);
                return;
            }
            catch (IOException) when (File.Exists(dest))
            {
                // Someone created that name between our check and the move: try the next free name.
            }
        }

        throw new IOException($"Could not find a free file name in {targetDir} after {maxAttempts} attempts.");
    }

    // Returns the path itself if it is free, otherwise "name (1).ext", "name (2).ext", ...
    static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;

        string dir = Path.GetDirectoryName(path) ?? "";
        string baseName = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);

        for (int i = 1; i < 100_000; i++)
        {
            string candidate = Path.Combine(dir, $"{baseName} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }

        throw new IOException($"Too many files with the name \"{baseName}{ext}\" in {dir}.");
    }

    // Finds the home directory, trying several sources.
    static string? ResolveHome()
    {
        var candidates = new List<string?>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("HOME"),
        };

        try { candidates.Add($"/home/{Environment.UserName}"); }
        catch (Exception) { /* UserName unavailable: ignore */ }

        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            try
            {
                string full = Path.GetFullPath(c);
                if (Directory.Exists(full)) return full.TrimEnd('/');
            }
            catch (Exception ex) when (IsFileSystemException(ex)) { /* try the next candidate */ }
        }

        return null;
    }

    // Reads ~/.config/user-dirs.dirs (XDG) so we respect the real folders of the system.
    static Dictionary<string, string> LoadXdgDirs(string home)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            string cfg = Path.Combine(home, ".config", "user-dirs.dirs");
            if (!File.Exists(cfg)) return result;

            foreach (var raw in File.ReadAllLines(cfg))
            {
                var line = raw.Trim();
                if (!line.StartsWith("XDG_", StringComparison.Ordinal)) continue;

                int eq = line.IndexOf('=');
                if (eq < 5) continue;

                string key = line[4..eq];
                if (!key.EndsWith("_DIR", StringComparison.Ordinal)) continue;
                key = key[..^4];

                string val = line[(eq + 1)..].Trim().Trim('"').Replace("$HOME", home);
                if (val.Length > 0) result[key] = val;
            }
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            Console.Error.WriteLine($"[warning] Could not read user-dirs.dirs, using default folder names: {ex.Message}");
            result.Clear();
        }

        return result;
    }

    // Uses the XDG folder when valid, otherwise falls back to ~/<defaultName>.
    static string ResolveDir(Dictionary<string, string> xdg, string key, string home, string defaultName)
    {
        string fallback = Path.Combine(home, defaultName);

        if (!xdg.TryGetValue(key, out var value)) return fallback;

        try
        {
            if (!Path.IsPathRooted(value)) return fallback;

            string full = Path.GetFullPath(value).TrimEnd('/');
            // XDG points a disabled folder to $HOME itself: never use the home root as a destination.
            if (full == home || full.Length == 0) return fallback;

            return full;
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            return fallback;
        }
    }

    static bool IsHidden(string path) => Path.GetFileName(path).StartsWith('.');

    static bool IsSymlink(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (IsFileSystemException(ex))
        {
            return true; // if we cannot even read its attributes, do not touch it
        }
    }

    // True when 'dir' is 'target' or any folder inside 'target'.
    static bool IsSameOrInside(string dir, string target)
    {
        if (string.Equals(dir, target, StringComparison.Ordinal)) return true;
        string prefix = target.EndsWith('/') ? target : target + "/";
        return dir.StartsWith(prefix, StringComparison.Ordinal);
    }

    // Every exception type that file system calls can reasonably throw.
    static bool IsFileSystemException(Exception ex) =>
        ex is UnauthorizedAccessException
           or IOException              // includes DirectoryNotFound, FileNotFound, PathTooLong, disk full, file in use
           or SecurityException
           or NotSupportedException
           or ArgumentException
           or InvalidOperationException;

    // Friendly, English explanation for the most common failures.
    static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "permission denied.",
        PathTooLongException        => "path is too long.",
        FileNotFoundException       => "file no longer exists (it was moved or deleted meanwhile).",
        DirectoryNotFoundException  => "directory no longer exists.",
        IOException io when io.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)
                                    => "no space left on the destination device.",
        IOException io              => io.Message,
        _                           => ex.Message,
    };

    static void PrintHelp()
    {
        Console.WriteLine(
@"File organizer
Moves files found in the folders inside your home directory into
folders named after their type (videos, audio, documents, torrents...).

Usage:
  dotnet run -- [only <formats> | except <formats>] [--apply] [-r]
  dotnet run -- help

Arguments:

  help (also: -h, --help)
      Shows this help and exits. Nothing is scanned or moved.

  only <formats> (also: --only)
      Organizes ONLY the listed formats; every other file is ignored.
      Works with any format, including ones outside the default
      categories (images, archives, or any extension you type).
      Cannot be combined with 'except'.

  except <formats> (also: --except)
      Normal behavior (all default categories), but the listed
      formats are ignored. Cannot be combined with 'only'.

  --apply
      Actually moves the files. Without it, the program runs as a
      dry run: it only prints what WOULD be moved and changes nothing.

  -r, --recursive
      Also scans subfolders of each folder, not just the files
      directly inside it. Files already inside their destination
      folder are left where they are.

  <formats>
      Used after 'only' or 'except'. Either:
        - a single extension: pdf, .pdf or *.pdf
        - a list in braces:   '{*.jpg, *.exe}' or '{jpg,exe}'
      Always put the list in quotes, otherwise the shell expands
      '*.jpg' into the files of the current folder.

Default categories and destinations (no filter):
  Videos       mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp  -> Videos
  Audio        mp3 wav flac ogg oga m4a aac opus wma aiff mid -> Music
  PDF          pdf                                            -> Documents/pdf
  Word         doc docx dot dotx odt rtf                      -> Documents/word
  Excel        xls xlsx xlsm ods csv                          -> Documents/excel
  PowerPoint   ppt pptx pps ppsx odp                          -> Documents/powerpoint
  Executables  exe msi AppImage run                           -> Downloads/executables
  Torrents     torrent                                        -> Downloads/torrents

Extra categories (only with 'only'):
  Images       jpg jpeg png gif bmp webp svg tiff heic ico    -> Pictures
  Archives     zip rar 7z tar gz xz zst bz2                   -> Downloads/archives

Examples:
  dotnet run -- only pdf
  dotnet run -- only '{*.jpg, *.exe}' --apply
  dotnet run -- except '{*.mp4, *.mkv}' --apply -r
  dotnet run -- --apply

Rules:
  - Scans the folders directly inside your home directory.
  - Hidden files and folders (starting with '.') are ignored.
  - Missing destination folders are created automatically.
  - Existing files are never overwritten: duplicates become 'name (1).ext'.
  - With 'only', formats without a known category (e.g. 'only xyz') go to ~/Downloads/<format>.
  - Images (jpg, png...) and archives (zip, rar...) are only handled with 'only'.");
    }
}