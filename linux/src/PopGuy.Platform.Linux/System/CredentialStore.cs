using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PopGuy.Core;
using PopGuy.Core.Secrets;
using PopGuy.Linux.Core.Diagnostics;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>
/// Secrets in the Secret Service (GNOME Keyring, KWallet) through libsecret's non-variadic <c>secret_password_*v_sync</c>
/// calls (spikes/decisions.md, libsecret), in the default collection. One item per <see cref="SecretIds"/> id, labelled
/// <c>dinh.thi.&lt;id with '/' as '.'&gt;</c> (<c>dinh.thi.PopGuy.provider.openai</c>), schema <see cref="SchemaName"/> with
/// one attribute <c>target</c> = that name in lower case (the Windows store compares target names case-insensitively
/// too). The secret is capped at <see cref="MaxSecretBytes"/> UTF-8 bytes, as on Windows.
/// <para>
/// Same failure shape as the Windows store, which the shared App code catches: <see cref="Win32Exception"/> with a plain
/// errno code (2 libsecret missing, 5 any other keyring failure, 13 keyring locked and the unlock refused), or
/// <see cref="ArgumentException"/>; none carries secret text. Every call blocks (a keyring prompt included): call it off
/// the UI thread, as the App already does. A lookup or delete in a locked keyring (an automatic sign-in) finds nothing
/// without a prompt, so the unlock is asked for first, once per run, and only for an id that was saved here (those ids,
/// never a secret, are kept in <c>keyring.json</c> beside the settings). The native copies of a secret are zeroed after
/// use; the returned string itself cannot be.
/// </para>
/// </summary>
public sealed class CredentialStore : ISecretStore
{
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE (5*512), the Windows limit the App checks keys against.</summary>
    public const int MaxSecretBytes = 2560;

    /// <summary>The libsecret schema of every secret (the item's <c>xdg:schema</c> attribute).</summary>
    public const string SchemaName = "dinh.thi.PopGuy.ApiKey";

    private const string TargetAttribute = "target";
    private const string LabelPrefix = "dinh.thi.";

    /// <summary>CRED_MAX_GENERIC_TARGET_NAME_LENGTH.</summary>
    private const int MaxIdLength = 32767;

    private const int ErrMissing = 2, ErrFailed = 5, ErrLocked = 13;

    private static readonly object Gate = new();
    private static bool s_unlockRefused;

    public string? Get(string id)
    {
        Validate(id);
        var attribute = Attribute(id);
        try
        {
            var secret = LibSecret.Lookup(attribute);
            if (secret is null && IsSaved(attribute))
            {
                EnsureUnlocked();
                secret = LibSecret.Lookup(attribute);
            }
            Remember(attribute, secret is not null);
            Probe("get", true);
            return secret;
        }
        catch (Win32Exception)
        {
            Probe("get", false);
            throw;
        }
    }

    public void Set(string id, string secret)
    {
        Validate(id);
        ArgumentNullException.ThrowIfNull(secret);
        var size = Encoding.UTF8.GetByteCount(secret);
        if (size > MaxSecretBytes)
            throw new ArgumentException($"The API key is longer than {MaxSecretBytes} bytes.", nameof(secret));
        var attribute = Attribute(id);
        try
        {
            LibSecret.Store(attribute, LabelPrefix + id.Replace('/', '.'), secret, size); // The store asks to unlock itself.
            Remember(attribute, true);
            Probe("set", true);
        }
        catch (Win32Exception)
        {
            Probe("set", false);
            throw;
        }
    }

    public bool Delete(string id)
    {
        Validate(id);
        var attribute = Attribute(id);
        try
        {
            if (IsSaved(attribute)) EnsureUnlocked();
            var removed = LibSecret.Clear(attribute);
            Remember(attribute, false);
            Probe("delete", true);
            return removed;
        }
        catch (Win32Exception)
        {
            Probe("delete", false);
            throw;
        }
    }

    /// <summary>An empty id, an embedded null or an over-long one is refused (the Windows rule).</summary>
    private static void Validate(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (id.Contains('\0') || id.Length > MaxIdLength)
            throw new ArgumentException("The secret id contains a null character or is too long.", nameof(id));
    }

    private static string Attribute(string id) => LabelPrefix + id.Replace('/', '.').ToLowerInvariant();

    private static void EnsureUnlocked()
    {
        lock (Gate)
        {
            if (!LibSecret.IsDefaultLocked()) return;
            if (s_unlockRefused || !LibSecret.UnlockDefault())
            {
                s_unlockRefused = true;
                throw new Win32Exception(ErrLocked, "The keyring is locked.");
            }
        }
    }

    private static string MarkerPath() => Path.Combine(AppPaths.Resolve().DataDirectory, "keyring.json");

    private static SortedSet<string> LoadMarker()
    {
        try
        {
            var path = MarkerPath();
            return File.Exists(path) ? JsonSerializer.Deserialize<SortedSet<string>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static bool IsSaved(string attribute)
    {
        lock (Gate) return LoadMarker().Contains(attribute);
    }

    private static void Remember(string attribute, bool saved)
    {
        lock (Gate)
        {
            var ids = LoadMarker();
            if (!(saved ? ids.Add(attribute) : ids.Remove(attribute))) return;
            try
            {
                var path = MarkerPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(ids));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The secret itself is saved; only the unlock prompt after an automatic sign-in is missing then.
            }
        }
    }

    /// <summary>One line to services.jsonl (DEBUG builds only): the operation and whether it worked, never an id or secret.</summary>
    [Conditional("DEBUG")]
    private static void Probe(string op, bool ok)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("services", new Dictionary<string, object?> { ["event"] = "secret", ["op"] = op, ["ok"] = ok });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"PopGuy: credentials: probe log write failed ({e.GetType().Name})");
        }
    }

    /// <summary>libsecret-1 and GLib through P/Invoke, as measured in the spike.</summary>
    private static class LibSecret
    {
        private const string Secret = "libsecret-1.so.0";
        private const string GLib = "libglib-2.0.so.0";
        private const string GObject = "libgobject-2.0.so.0";

        // struct SecretSchema on LP64: name (0), flags (8), attributes[32] of { name, type } (16, 16 bytes each), then
        // reserved fields up to 592 bytes. Zeroed: flags SECRET_SCHEMA_NONE, attribute type STRING, list end.
        private const int SchemaSize = 600;
        private static readonly Lazy<IntPtr> s_schema = new(CreateSchema);

        public static string? Lookup(string attribute)
        {
            var value = Call(attribute, schema_attrs =>
            {
                var password = secret_password_lookupv_sync(schema_attrs.Schema, schema_attrs.Table, IntPtr.Zero, out var error);
                return (password, error);
            });
            if (value == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(value);
            }
            finally
            {
                secret_password_free(value); // Clears the memory, then frees it.
            }
        }

        public static void Store(string attribute, string label, string secret, int size)
        {
            // A NUL-terminated native copy that is zeroed before it is freed (a marshalled string would not be).
            var bytes = GC.AllocateUninitializedArray<byte>(size + 1, pinned: true);
            var native = IntPtr.Zero;
            try
            {
                Encoding.UTF8.GetBytes(secret, bytes);
                bytes[size] = 0;
                native = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, native, bytes.Length);
                Call(attribute, schema_attrs =>
                {
                    var ok = secret_password_storev_sync(
                        schema_attrs.Schema, schema_attrs.Table, null, label, native, IntPtr.Zero, out var error);
                    return (ok ? new IntPtr(1) : IntPtr.Zero, error);
                });
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                if (native != IntPtr.Zero)
                {
                    Marshal.Copy(bytes, 0, native, bytes.Length);
                    Marshal.FreeHGlobal(native);
                }
            }
        }

        /// <summary>False when nothing was saved (FALSE without a GError).</summary>
        public static bool Clear(string attribute) =>
            Call(attribute, schema_attrs =>
            {
                var removed = secret_password_clearv_sync(schema_attrs.Schema, schema_attrs.Table, IntPtr.Zero, out var error);
                return (removed ? new IntPtr(1) : IntPtr.Zero, error);
            }) != IntPtr.Zero;

        /// <summary>The default collection exists and is locked; false when it can't be read.</summary>
        public static bool IsDefaultLocked() => WithDefault((_, collection) => secret_collection_get_locked(collection) != 0);

        /// <summary>Shows the keyring's unlock prompt and waits for the answer; false when it was refused or failed.</summary>
        public static bool UnlockDefault() => WithDefault((service, collection) =>
        {
            var objects = g_list_append(IntPtr.Zero, collection);
            try
            {
                var unlocked = secret_service_unlock_sync(service, objects, IntPtr.Zero, IntPtr.Zero, out var error);
                if (error != IntPtr.Zero) g_error_free(error);
                return unlocked > 0;
            }
            finally
            {
                g_list_free(objects);
            }
        });

        /// <summary>Runs <paramref name="use"/> on the Secret Service and its default collection; false without one.</summary>
        private static bool WithDefault(Func<IntPtr, IntPtr, bool> use)
        {
            try
            {
                // Unlike the password calls, secret_collection_for_alias_sync takes no NULL service.
                var service = secret_service_get_sync(0, IntPtr.Zero, out var error);
                if (error != IntPtr.Zero) g_error_free(error);
                if (service == IntPtr.Zero) return false;
                var collection = IntPtr.Zero;
                try
                {
                    collection = secret_collection_for_alias_sync(service, "default", 0, IntPtr.Zero, out error);
                    if (error != IntPtr.Zero) g_error_free(error);
                    return collection != IntPtr.Zero && use(service, collection);
                }
                finally
                {
                    if (collection != IntPtr.Zero) g_object_unref(collection);
                    g_object_unref(service);
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new Win32Exception(ErrMissing, "libsecret is not installed.");
            }
        }

        /// <summary>Runs <paramref name="call"/> with the schema and a { target: attribute } table; a GError throws
        /// <see cref="Win32Exception"/> (its message is libsecret's, never a secret), after the native table and strings
        /// are freed.</summary>
        private static IntPtr Call(string attribute, Func<(IntPtr Schema, IntPtr Table), (IntPtr Result, IntPtr Error)> call)
        {
            IntPtr result, error;
            var name = IntPtr.Zero;
            var value = IntPtr.Zero;
            var table = IntPtr.Zero;
            try
            {
                var schema = s_schema.Value;
                name = Marshal.StringToCoTaskMemUTF8(TargetAttribute);
                value = Marshal.StringToCoTaskMemUTF8(attribute);
                table = NewStringTable();
                g_hash_table_insert(table, name, value);
                (result, error) = call((schema, table));
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new Win32Exception(ErrMissing, "libsecret is not installed.");
            }
            finally
            {
                if (table != IntPtr.Zero) g_hash_table_unref(table); // Owns neither key nor value.
                Marshal.FreeCoTaskMem(name);
                Marshal.FreeCoTaskMem(value);
            }
            if (error == IntPtr.Zero) return result;
            // GError { GQuark domain; gint code; gchar *message; }
            var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
            g_error_free(error);
            throw new Win32Exception(ErrFailed, $"The keyring refused the request: {message}");
        }

        private static IntPtr CreateSchema()
        {
            var schema = Marshal.AllocHGlobal(SchemaSize); // Lives as long as the process.
            Marshal.Copy(new byte[SchemaSize], 0, schema, SchemaSize);
            Marshal.WriteIntPtr(schema, 0, Marshal.StringToCoTaskMemUTF8(SchemaName));
            Marshal.WriteIntPtr(schema, 16, Marshal.StringToCoTaskMemUTF8(TargetAttribute));
            return schema;
        }

        private static IntPtr NewStringTable()
        {
            var glib = NativeLibrary.Load(GLib);
            return g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
        }

        [DllImport(Secret, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool secret_password_storev_sync(
            IntPtr schema, IntPtr attributes, [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string label, IntPtr password, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern void secret_password_free(IntPtr password);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_service_get_sync(int flags, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern IntPtr secret_collection_for_alias_sync(
            IntPtr service, [MarshalAs(UnmanagedType.LPUTF8Str)] string alias, int flags, IntPtr cancellable, out IntPtr error);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern int secret_collection_get_locked(IntPtr collection);

        [DllImport(Secret, ExactSpelling = true)]
        private static extern int secret_service_unlock_sync(
            IntPtr service, IntPtr objects, IntPtr cancellable, IntPtr unlocked, out IntPtr error);

        [DllImport(GObject, ExactSpelling = true)]
        private static extern void g_object_unref(IntPtr instance);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern IntPtr g_list_append(IntPtr list, IntPtr data);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_list_free(IntPtr list);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern IntPtr g_hash_table_new(IntPtr hashFunc, IntPtr keyEqualFunc);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_hash_table_unref(IntPtr table);

        [DllImport(GLib, ExactSpelling = true)]
        private static extern void g_error_free(IntPtr error);
    }
}
