using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

static class Backups
{
    public const int Keep = 10;
    const string Stamp = "yyyyMMdd-HHmmss-fff", Utc = "yyyyMMdd-HHmmss-fff'Z'";
    public static string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GLite", "backups");

    public class Entry
    {
        public string File;
        public DateTime When;
        public bool First;
        public Dictionary<string, byte[]> Data;

        public byte[] Get(string key) { byte[] bytes; return Data.TryGetValue(key, out bytes) ? bytes : null; }

        public G515Profile.Files Files
        {
            get
            {
                return new G515Profile.Files
                {
                    FactoryProfile = Get("0101"), FactoryDir = Get("0100"),
                    UserProfile = Get("0008"), UserDir = Get("0000")
                };
            }
        }
    }

    public static string Folder(string device) { return Path.Combine(Root, device); }

    static string Hex(byte[] bytes)
    {
        if (bytes == null) return "";
        var chars = new char[bytes.Length * 2];
        const string digits = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            chars[i * 2] = digits[value >> 4];
            chars[i * 2 + 1] = digits[value & 0x0F];
        }
        return new string(chars);
    }

    static int HexValue(char character)
    {
        if (character >= '0' && character <= '9') return character - '0';
        if (character >= 'a' && character <= 'f') return character - 'a' + 10;
        if (character >= 'A' && character <= 'F') return character - 'A' + 10;
        throw new FormatException("Invalid hex character: " + character);
    }

    public static byte[] Bytes(string hex)
    {
        if (hex == "") return null;
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(HexValue(hex[i * 2]) << 4 | HexValue(hex[i * 2 + 1]));
        return bytes;
    }

    static bool Same(byte[] first, byte[] second) { return first == null ? second == null : second != null && first.SequenceEqual(second); }

    static bool Same(Dictionary<string, byte[]> first, Dictionary<string, byte[]> second)
    {
        return first.Count == second.Count && first.All(pair => second.ContainsKey(pair.Key) && Same(pair.Value, second[pair.Key]));
    }

    public static Dictionary<string, byte[]> FromFiles(G515Profile.Files files)
    {
        return new Dictionary<string, byte[]>
        {
            { "0101", files.FactoryProfile }, { "0100", files.FactoryDir },
            { "0008", files.UserProfile }, { "0000", files.UserDir }
        };
    }

    public static void Save(string device, G515Profile.Files files, string who = null) { Save(device, FromFiles(files), who); }

    static bool ParseFileName(string file, out DateTime when, out bool first)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        first = name.StartsWith("first-");
        if (first) name = name.Substring(6);
        return DateTime.TryParseExact(name, Utc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out when)
            || DateTime.TryParseExact(name, Stamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out when);
    }

    static Dictionary<string, byte[]> ReadData(string file)
    {
        return File.ReadAllLines(file)
            .Where(line => line.Length > 4 && line[4] == '=')
            .ToDictionary(line => line.Substring(0, 4), line => Bytes(line.Substring(5).Trim()));
    }

    class FileMeta { public string File; public DateTime When; public bool First; }

    static List<FileMeta> ListMeta(string device)
    {
        var entries = new List<FileMeta>();
        string[] files;
        try { files = Directory.GetFiles(Folder(device), "*.txt"); }
        catch (Exception) { return entries; }
        foreach (var file in files)
        {
            DateTime when;
            bool first;
            if (ParseFileName(file, out when, out first))
                entries.Add(new FileMeta { File = file, When = when, First = first });
        }
        return entries.OrderByDescending(entry => entry.When).ToList();
    }

    public static void Save(string device, Dictionary<string, byte[]> data, string who = null)
    {
        try
        {
            var meta = ListMeta(device);
            if (meta.Count > 0)
            {
                try
                {
                    if (Same(ReadData(meta[0].File), data)) return;
                }
                catch (Exception) { }
            }
            var dir = Folder(device);
            Directory.CreateDirectory(dir);
            var now = DateTime.UtcNow;
            var when = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
            // Two backups in the same millisecond would share a name (the second replacing the first) or a time (sorting them at random).
            while (meta.Any(entry => entry.When == when)) when = when.AddMilliseconds(1);
            var name = (meta.Count == 0 ? "first-" : "") + when.ToString(Utc, CultureInfo.InvariantCulture) + ".txt";
            var path = Path.Combine(dir, name);
            File.WriteAllLines(path, data.Select(pair => pair.Key + "=" + Hex(pair.Value)));
            if (who != null) Log.Add(who, "backup", data.Count == 1 ? "sector " + data.Keys.First() : data.Count + " files");
            if (meta.Count > 0)
                foreach (var old in meta.Where(entry => !entry.First).Skip(Keep - 1)) File.Delete(old.File);
        }
        catch (Exception ex)
        {
            if (ex is IOException || ex is UnauthorizedAccessException)
                throw new RefusedException("Couldn't make a backup, so nothing was written: " + ex.Message);
            throw;
        }
    }

    public static List<Entry> List(string device)
    {
        var entries = new List<Entry>();
        foreach (var meta in ListMeta(device))
        {
            try { entries.Add(new Entry { File = meta.File, When = meta.When, First = meta.First, Data = ReadData(meta.File) }); }
            catch (Exception) { }
        }
        return entries;
    }

    public static void Move(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (!Directory.Exists(Folder(from))) return;
            if (!Directory.Exists(Folder(to))) { Directory.Move(Folder(from), Folder(to)); return; }
            // Both exist when the device was already seen under its new key (the PRO X SUPERLIGHT, renamed after a write in 0.1.4).
            // Each folder's first backup stays one.
            foreach (var file in Directory.GetFiles(Folder(from)))
                File.Move(file, Path.Combine(Folder(to), Path.GetFileName(file)));
            Directory.Delete(Folder(from));
        }
        catch (Exception) { }
    }
}
