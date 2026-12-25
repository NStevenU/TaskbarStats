namespace TaskbarStats;

/// <summary>Aids for development. They do nothing in a release build, which may run as administrator.</summary>
internal static class Debug_
{
    /// <summary>Value of a test environment variable; always null in a release build.</summary>
    public static string? Hook(string name)
    {
#if DEBUG
        return Environment.GetEnvironmentVariable(name);
#else
        return null;
#endif
    }

    [System.Diagnostics.Conditional("DEBUG")]
    public static void Log(Exception ex)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "ts_error.log"), ex + Environment.NewLine); } catch { }
    }
}
