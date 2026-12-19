using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace Tedd.Defrag.Cleanup;

public static partial class UserProfiles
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
                result.Add(new UserProfile(System.IO.Path.GetFileName(path.TrimEnd('\\')), path, sid));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    /// <summary>
    /// SID of the user signed in to this Windows session. With over-the-shoulder elevation the
    /// process runs as an administrator account while a standard user is signed in; that user counts
    /// as the current user. Falls back to the process account.
    /// </summary>
    public static string? SessionUserSid()
    {
        try
        {
            string? user = SessionString(WTSUserName), domain = SessionString(WTSDomainName);
            if (!string.IsNullOrEmpty(user))
                return new NTAccount(string.IsNullOrEmpty(domain) ? user : $@"{domain}\{user}").Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (SystemException) { } // Unmapped account or unavailable session information.
        return WindowsIdentity.GetCurrent().User?.Value;
    }

    private const int WTSUserName = 5, WTSDomainName = 7;

    private static unsafe string? SessionString(int infoClass)
    {
        if (!WTSQuerySessionInformationW(0, -1, infoClass, out char* buffer, out _)) return null;
        try { return new string(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass, out char* buffer, out uint bytes);

    [LibraryImport("wtsapi32.dll")]
    private static unsafe partial void WTSFreeMemory(void* memory);
}
