namespace QuickDrop.Desktop.Data;

/// <summary>
/// Centralizes the on-disk locations QuickDrop uses. Tests and the isolated release
/// harness can redirect every path by setting the QUICKDROP_DATA_DIR environment
/// variable, so they never touch a real user profile.
/// </summary>
public static class AppPaths
{
    public const string DataDirectoryVariable = "QUICKDROP_DATA_DIR";

    public static string DataDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(DataDirectoryVariable);
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                return Path.GetFullPath(overridden);
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDrop");
        }
    }

    public static string DatabaseFile => Path.Combine(DataDirectory, "quickdrop.db");

    public static string PwaDirectory => Path.Combine(DataDirectory, "pwa");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");
}
