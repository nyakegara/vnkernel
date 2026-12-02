using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NovelEngine.Collaboration.GitHub;

namespace NovelEngine.Collaboration.Credentials;

public sealed class GitHubCredential(string accessToken, UserIdentity user, DateTimeOffset? expiresAt)
{
    public UserIdentity User { get; } = user;
    public DateTimeOffset? ExpiresAt { get; } = expiresAt;
    public string GetAccessToken() => accessToken;
}

public interface IGitHubCredentialStore
{
    GitHubCredential? Read();
    void Write(GitHubCredential credential);
    void Delete();
}

[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore : IGitHubCredentialStore
{
    private const string Target = "NovelEngine/GitHub";
    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;
    private const int NotFound = 1168;
    private const int MaxBlobSize = 2560;

    public GitHubCredential? Read()
    {
        if (!CredRead(Target, Generic, 0, out var pointer))
        {
            if (Marshal.GetLastPInvokeError() == NotFound)
                return null;
            throw StorageError();
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (credential.BlobSize is 0 or > MaxBlobSize || credential.Blob == IntPtr.Zero)
                throw StorageError();

            var bytes = new byte[credential.BlobSize];
            try
            {
                Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                var stored = JsonSerializer.Deserialize<CredentialBlob>(bytes);
                if (stored?.User is null || stored.User.Id <= 0 ||
                    string.IsNullOrWhiteSpace(stored.User.Login) || string.IsNullOrWhiteSpace(stored.AccessToken))
                    throw StorageError();
                return new GitHubCredential(stored.AccessToken, stored.User, stored.ExpiresAt);
            }
            catch (JsonException)
            {
                throw StorageError();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Write(GitHubCredential credential)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new CredentialBlob(credential.GetAccessToken(), credential.User, credential.ExpiresAt));
        var pin = default(GCHandle);
        try
        {
            if (bytes.Length > MaxBlobSize)
                throw StorageError();
            pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            var native = new NativeCredential
            {
                Type = Generic,
                TargetName = Target,
                BlobSize = (uint)bytes.Length,
                Blob = pin.AddrOfPinnedObject(),
                Persist = PersistLocalMachine,
                UserName = credential.User.Login
            };
            if (!CredWrite(ref native, 0))
                throw StorageError();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (pin.IsAllocated)
                pin.Free();
        }
    }

    public void Delete()
    {
        if (!CredDelete(Target, Generic, 0) && Marshal.GetLastPInvokeError() != NotFound)
            throw StorageError();
    }

    private static GitHubException StorageError() => new(GitHubError.CredentialStoreUnavailable);

    private sealed record CredentialBlob(string AccessToken, UserIdentity User, DateTimeOffset? ExpiresAt);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
