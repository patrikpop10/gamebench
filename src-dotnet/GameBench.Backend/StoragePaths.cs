namespace GameBench.Backend;

internal static class StoragePaths
{
    public static string DataRoot
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("GAMEBENCH_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overridden))
                return Path.GetFullPath(overridden);

            string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            string home = Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string root = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(home, ".local", "share");
            return Path.Combine(root, "gamebench", "data");
        }
    }

    public static string TablesDirectory => Path.Combine(DataRoot, "tables");
    public static string SnapshotsDirectory => Path.Combine(DataRoot, "snapshots");

    public static string NormalizeTableName(string? name)
    {
        string trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("Table name is required.");

        char[] chars = trimmed.Select(c =>
            char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '_').ToArray();
        string clean = new string(chars).Trim().Trim('.');
        if (clean.Length == 0 || clean is "." or "..")
            throw new ArgumentException("Invalid table name.");
        if (clean.Length > 64)
            clean = clean[..64].Trim();
        return clean;
    }

    public static string NormalizeSnapshotId(string? id)
    {
        string value = (id ?? "").Trim();
        if (value.Length == 0 || value.Length > 64 ||
            value.Any(c => !char.IsLetterOrDigit(c) && c is not '-' and not '_'))
        {
            throw new ArgumentException("Invalid snapshot id.");
        }
        return value;
    }
}
