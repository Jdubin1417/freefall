using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Freefall.Core.Secrets;

/// <summary>Where API keys live: a store the brain launcher reads from.</summary>
public interface ISecretStore
{
    string? Get(string name);

    void Set(string name, string value);

    void Delete(string name);

    bool Has(string name) => !string.IsNullOrEmpty(Get(name));
}

/// <summary>
/// API keys in Windows Credential Manager (generic credentials, DPAPI under
/// the user's logon), as the Mac app keeps them in the Keychain. Target
/// <c>Freefall/OPENAI_API_KEY</c>; the value is never written to a file, a
/// log, a command line or the session.
/// </summary>
public sealed partial class CredentialStore : ISecretStore
{
    public const string Prefix = "Freefall/";

    const int CredTypeGeneric = 1;
    const int CredPersistLocalMachine = 2;
    const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public int Flags;
        public int Type;
        public nint TargetName;
        public nint Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public nint CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, int type, int flags, out nint credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(ref Credential credential, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, int type, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
    private static partial void CredFree(nint buffer);

    static void Check(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException("a key name is letters, digits and _", nameof(name));
        }
    }

    public string? Get(string name)
    {
        Check(name);
        if (!CredRead(Prefix + name, CredTypeGeneric, 0, out var p))
        {
            return null;
        }
        try
        {
            var c = Marshal.PtrToStructure<Credential>(p);
            if (c.CredentialBlobSize <= 0 || c.CredentialBlob == 0)
            {
                return null;
            }
            var bytes = new byte[c.CredentialBlobSize];
            Marshal.Copy(c.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(p);
        }
    }

    public void Set(string name, string value)
    {
        Check(name);
        value = value.Trim();
        if (value.Length == 0)
        {
            Delete(name);
            return;
        }
        var blob = Encoding.Unicode.GetBytes(value);
        var target = Marshal.StringToHGlobalUni(Prefix + name);
        var user = Marshal.StringToHGlobalUni(Environment.UserName);
        var data = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, data, blob.Length);
            var c = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                CredentialBlobSize = blob.Length,
                CredentialBlob = data,
                Persist = CredPersistLocalMachine,
                UserName = user,
            };
            if (!CredWrite(ref c, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Credential Manager did not keep the key");
            }
        }
        finally
        {
            // The key leaves no copy in unmanaged memory.
            for (var i = 0; i < blob.Length; i++)
            {
                Marshal.WriteByte(data, i, 0);
            }
            Array.Clear(blob);
            Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
        }
    }

    public void Delete(string name)
    {
        Check(name);
        if (!CredDelete(Prefix + name, CredTypeGeneric, 0) && Marshal.GetLastPInvokeError() != ErrorNotFound)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Credential Manager did not remove the key");
        }
    }
}

/// <summary>Keys in memory, for tests.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    readonly Dictionary<string, string> _keys = [];

    public string? Get(string name) => _keys.TryGetValue(name, out var v) ? v : null;

    public void Set(string name, string value) => _keys[name] = value;

    public void Delete(string name) => _keys.Remove(name);
}
