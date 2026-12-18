using Microsoft.Win32;

namespace Tedd.Defrag.Cleanup;

public static class UserProfiles
{
    /// <summary>
    /// Local and domain user profiles from the registry profile list. The application runs
    /// elevated, possibly as another account, so the current process environment is not used.
    /// Service and system profiles (SIDs other than S-1-5-21-*) are excluded.
    /// </summary>
    public static IReadOnlyList<UserProfile> Discover()
    {
        var result = new List<UserProfile>();
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (list == null) return result;
            foreach (string sid in list.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) || sid.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                using var key = list.OpenSubKey(sid);
                if (key?.GetValue("ProfileImagePath") is not string raw) continue;
                string path = Environment.ExpandEnvironmentVariables(raw);
                if (!Directory.Exists(path)) continue;
                if (result.Any(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(new UserProfile(System.IO.Path.GetFileName(path.TrimEnd('\\')), path));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }
}
