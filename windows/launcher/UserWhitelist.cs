using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal static class UserWhitelist
{
    private static readonly object _lock = new object();
    private static DateTime _lastWriteUtc = DateTime.MinValue;
    private static List<string> _entries = new List<string>();

    public static string FilePath
    {
        get
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, "intelbyte"), "whitelist.txt");
        }
    }

    public static int Count
    {
        get
        {
            lock (_lock)
            {
                EnsureLoadedLocked();
                return _entries.Count;
            }
        }
    }

    public static List<string> GetAll()
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            return new List<string>(_entries);
        }
    }

    public static bool Add(string entry)
    {
        var norm = Normalize(entry);
        if (string.IsNullOrEmpty(norm)) return false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            for (var i = 0; i < _entries.Count; i++)
                if (string.Equals(_entries[i], norm, StringComparison.OrdinalIgnoreCase))
                    return false;
            _entries.Add(norm);
            SaveLocked();
            return true;
        }
    }

    public static bool Remove(string entry)
    {
        var norm = Normalize(entry);
        if (string.IsNullOrEmpty(norm)) return false;
        lock (_lock)
        {
            EnsureLoadedLocked();
            var removed = false;
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_entries[i], norm, StringComparison.OrdinalIgnoreCase))
                {
                    _entries.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed) SaveLocked();
            return removed;
        }
    }

    public static bool IsWhitelisted(string processName, string exePath)
    {
        lock (_lock)
        {
            EnsureLoadedLocked();
            if (_entries.Count == 0) return false;

            var p = string.IsNullOrEmpty(exePath) ? "" : exePath.Replace('/', '\\').Trim();
            var n = (processName ?? "").Trim();
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                n = n.Substring(0, n.Length - 4);

            for (var i = 0; i < _entries.Count; i++)
            {
                var item = _entries[i];
                if (string.IsNullOrEmpty(item)) continue;

                // Full file path or folder prefix match
                if (item.IndexOf('\\') >= 0)
                {
                    if (!string.IsNullOrEmpty(p))
                    {
                        if (string.Equals(p, item, StringComparison.OrdinalIgnoreCase))
                            return true;
                        var dirPrefix = item.EndsWith("\\") ? item : (item + "\\");
                        if (p.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                else
                {
                    var itemName = item.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? item.Substring(0, item.Length - 4)
                        : item;
                    if (!string.IsNullOrEmpty(n) && string.Equals(n, itemName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
    }

    private static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Trim().Trim('"').Replace('/', '\\');
    }

    private static void EnsureLoadedLocked()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
            {
                if (_entries.Count > 0) _entries.Clear();
                _lastWriteUtc = DateTime.MinValue;
                return;
            }
            var wt = File.GetLastWriteTimeUtc(path);
            if (wt == _lastWriteUtc) return;
            _lastWriteUtc = wt;
            var list = new List<string>();
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            for (var i = 0; i < lines.Length; i++)
            {
                var norm = Normalize(lines[i]);
                if (string.IsNullOrEmpty(norm) || norm.StartsWith("#")) continue;
                list.Add(norm);
            }
            _entries = list;
        }
        catch { }
    }

    private static void SaveLocked()
    {
        try
        {
            var path = FilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllLines(path, _entries.ToArray(), Encoding.UTF8);
            _lastWriteUtc = File.GetLastWriteTimeUtc(path);
        }
        catch { }
    }
}
