namespace Atomic.Vault;

public static class CloudVaultStorage
{
    public static string LocalDirectory(string home)
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(!string.IsNullOrEmpty(data) && Path.IsPathFullyQualified(data) ? data :
            Path.Combine(home, ".local", "share"), "atomic", "vault");
    }
}
