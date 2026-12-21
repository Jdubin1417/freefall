namespace Freefall.Core.Brain;

/// <summary>Finds a Python with the brain installed.</summary>
public static class PythonLocator
{
    /// <summary>
    /// In order: the path set in Settings; the bundled brain of an install
    /// (<c>&lt;install&gt;\brain\python\python.exe</c>, the app in
    /// <c>&lt;install&gt;\app</c> or <c>&lt;install&gt;\bin</c>); <c>FREEFALL_PYTHON</c>;
    /// a checkout's <c>.venv</c> (<c>make venv</c>) above the app.
    /// </summary>
    public static string? Find(string? configured, string appDir, Func<string, bool>? exists = null, Func<string, string?>? env = null)
    {
        exists ??= File.Exists;
        env ??= Environment.GetEnvironmentVariable;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return exists(configured) ? configured : null;
        }
        foreach (var candidate in new[]
                 {
                     Path.Combine(appDir, "brain", "python", "python.exe"),
                     Path.GetFullPath(Path.Combine(appDir, "..", "brain", "python", "python.exe")),
                 })
        {
            if (exists(candidate))
            {
                return candidate;
            }
        }
        if (env("FREEFALL_PYTHON") is { Length: > 0 } fromEnv && exists(fromEnv))
        {
            return fromEnv;
        }
        for (var dir = new DirectoryInfo(appDir); dir is not null; dir = dir.Parent)
        {
            var venv = Path.Combine(dir.FullName, ".venv", "Scripts", "python.exe");
            if (exists(venv) && exists(Path.Combine(dir.FullName, "pyproject.toml")))
            {
                return venv;
            }
        }
        return null;
    }

    /// <summary>Whether this Python is the installer's own (isolated: <c>-I</c> is safe and right).</summary>
    public static bool IsBundled(string python) =>
        python.EndsWith(Path.Combine("brain", "python", "python.exe"), StringComparison.OrdinalIgnoreCase);
}
