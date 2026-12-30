using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

static class Settings
{
    static readonly string[] Defaults = { "check-updates=1", "auto-update=0", "skip-version=", "tray-tip-shown=0", "theme=system" };
    static string location;
    public static string Location
    {
        get { if (location == null) location = Locate(); return location; }
        set { lock (gate) { location = value; cached = null; cachedAt = null; loaded = false; } }
    }

    static string Locate()
    {
        var here = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");
        if (Writable(here)) return here;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GLite");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.txt");
    }

    public static bool Writable(string file)
    {
        try { using (new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite)) { } return true; }
        // Held by another program for a moment (ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION): still the one to use.
        catch (IOException ex) { int error = ex.HResult & 0xFFFF; return error == 32 || error == 33; }
        catch { return false; }
    }

    // The scan's thread changes settings too: a change is read and written by one thread at a time.
    static readonly object gate = new object();

    // The lines read last, for when the file can't be read; loaded once a read worked. Until then nothing is written: a change on top
    // of the defaults alone would replace every preset in the file.
    static string[] lastLines = new string[0];
    static bool loaded;
    static Dictionary<string, string> cached;
    static string cachedAt;

    // Another program can hold the file for a moment (an antivirus scan, a sync client): a read or write is tried again a few times,
    // and a read that still fails gives what was read last. A mouse screen's timer reading it threw out of G-Lite.
    static T Retry<T>(Func<T> action, T failed)
    {
        for (int attempt = 0; ; attempt++)
            try { return action(); }
            catch (IOException) { if (attempt == 4) return failed; System.Threading.Thread.Sleep(20); }
            catch (UnauthorizedAccessException) { if (attempt == 4) return failed; System.Threading.Thread.Sleep(20); }
    }

    static Dictionary<string, string> Read()
    {
        if (cached != null && loaded && cachedAt == Location) return cached;
        var settings = new Dictionary<string, string>();
        var lines = Retry(() =>
        {
            if (!loaded) Recover(Location);
            return File.Exists(Location) ? File.ReadAllLines(Location) : new string[0];
        }, null);
        if (lines == null) lines = lastLines;
        else { lastLines = lines; loaded = true; }
        foreach (var line in Defaults.Concat(lines))
        {
            int equalsAt = line.IndexOf('=');
            if (equalsAt > 0) settings[line.Substring(0, equalsAt).Trim()] = line.Substring(equalsAt + 1).Trim();
        }
        if (loaded) { cached = settings; cachedAt = Location; }
        return settings;
    }

    static bool Write(Dictionary<string, string> settings)
    {
        if (!loaded) return false;
        var lines = settings.Select(pair => pair.Key + "=" + pair.Value).ToArray();
        if (WriteLines(Location, lines))
        {
            lastLines = lines;
            cached = settings;
            cachedAt = Location;
            return true;
        }
        // Not on this thread, which holds the lock: Log reads a setting when it's first used.
        System.Threading.Tasks.Task.Run(() => Log.Add("", "error", "settings.txt couldn't be written"));
        return false;
    }

    // To a new file that then takes the old one's place: G-Lite stopped halfway, or a power cut, leaves the old one whole. False when
    // it couldn't be written. In a folder that takes no new files, or doesn't let go of the old one, the file itself is written.
    public static bool WriteLines(string file, string[] lines)
    {
        return Retry(() =>
        {
            try
            {
                using (var stream = new FileStream(file + ".new", FileMode.Create))
                using (var writer = new StreamWriter(stream))
                {
                    foreach (var line in lines) writer.WriteLine(line);
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(file)) File.Replace(file + ".new", file, null, true);
                else File.Move(file + ".new", file);
            }
            catch (UnauthorizedAccessException)
            {
                File.WriteAllLines(file, lines);
                // Older from the next write on: Recover mustn't find it.
                try { File.Delete(file + ".new"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return true;
        }, false);
    }

    // File.Replace isn't one step: G-Lite stopped inside it can leave only the new file, whole. Called before the first read. The file
    // may be there but empty: Locate makes it. One that fails throws, so the read fails too: a write would replace the new file.
    public static void Recover(string file)
    {
        var written = new FileInfo(file + ".new");
        if (!written.Exists || written.Length == 0 || File.Exists(file) && new FileInfo(file).Length > 0) return;
        File.Delete(file);
        written.MoveTo(file);
    }

    public static void Init()
    {
        lock (gate)
        {
            loaded = false;
            cached = null;
            cachedAt = null;
            var settings = Read();
            if (!File.Exists(Location) || new FileInfo(Location).Length == 0) Write(settings);
        }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\GLite", false); } catch { }
        Rename("set.", "profile.g515.");
    }

    public static void Rename(string from, string to)
    {
        lock (gate)
        {
            var settings = new Dictionary<string, string>(Read());
            var old = settings.Keys.Where(key => key.StartsWith(from)).ToList();
            if (old.Count == 0) return;
            foreach (var key in old)
            {
                var newKey = to + key.Substring(from.Length);
                if (!settings.ContainsKey(newKey)) settings[newKey] = settings[key];
                settings.Remove(key);
            }
            Write(settings);
        }
    }

    public static string Get(string key)
    {
        lock (gate)
        {
            string value;
            return Read().TryGetValue(key, out value) ? value : "";
        }
    }

    public static IEnumerable<string> Keys() { lock (gate) return Read().Keys.ToList(); }

    public static Dictionary<string, string> All() { lock (gate) return new Dictionary<string, string>(Read()); }

    public static void Remove(string key)
    {
        lock (gate)
        {
            var current = Read();
            if (!current.ContainsKey(key)) return;
            var next = new Dictionary<string, string>(current);
            next.Remove(key);
            Write(next);
        }
    }

    public static void Set(string key, string value)
    {
        lock (gate)
        {
            var current = Read();
            string was;
            if (current.TryGetValue(key, out was) && was == value) return;
            var next = new Dictionary<string, string>(current);
            next[key] = value;
            Write(next);
        }
    }

    public static void SetMany(IEnumerable<KeyValuePair<string, string>> updates, IEnumerable<string> removals)
    {
        lock (gate)
        {
            var current = Read();
            var next = new Dictionary<string, string>(current);
            bool changed = false;
            if (updates != null)
                foreach (var pair in updates)
                {
                    string was;
                    if (!next.TryGetValue(pair.Key, out was) || was != pair.Value)
                    {
                        next[pair.Key] = pair.Value;
                        changed = true;
                    }
                }
            if (removals != null)
                foreach (var key in removals)
                    if (next.Remove(key)) changed = true;
            if (changed) Write(next);
        }
    }
}
