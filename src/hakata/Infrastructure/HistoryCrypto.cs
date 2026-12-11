using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>
/// AES-256-GCM for the history snapshot on disk. The database itself lives in memory; every Save
/// serializes it to a temp file, encrypts that, verifies the ciphertext by decrypting it again, and
/// only then atomically replaces history.db — a crash mid-save leaves the previous file intact.
/// The 32-byte key is random per install: DPAPI-wrapped on Windows (same scheme as the API keys in
/// settings.json), a raw 0600 file off Windows. No SQLCipher/SEE: AES-GCM is in the BCL, so there is
/// no native encryption dependency to license.
/// </summary>
internal static class HistoryCrypto
{
    // file layout: magic + 12-byte GCM nonce + 16-byte GCM tag + ciphertext
    static readonly byte[] Magic = "OTENC1"u8.ToArray();
    const int NonceSize = 12;
    const int TagSize = 16;

    public static bool IsEncrypted(byte[] file) => file.AsSpan().StartsWith(Magic);

    /// <summary>
    /// True when the file at <paramref name="path"/> starts with the magic. Reads only the first
    /// <see cref="Magic"/> bytes, never the whole file, so the posture for an oversized store can
    /// be decided without sizing any buffer from it.
    /// </summary>
    public static bool IsEncryptedAt(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
        var head = new byte[Magic.Length];
        return fs.ReadAtLeast(head, Magic.Length, throwOnEndOfStream: false) == Magic.Length
            && head.AsSpan().SequenceEqual(Magic);
    }

    public static byte[] Encrypt(byte[] key, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plaintext.Length];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plaintext, cipher, tag);
        var file = new byte[Magic.Length + NonceSize + TagSize + cipher.Length];
        Magic.CopyTo(file, 0);
        nonce.CopyTo(file, Magic.Length);
        tag.CopyTo(file, Magic.Length + NonceSize);
        cipher.CopyTo(file, Magic.Length + NonceSize + TagSize);
        return file;
    }

    /// <summary>Throws <see cref="CryptographicException"/> on a tampered or wrongly-keyed file.</summary>
    public static byte[] Decrypt(byte[] key, byte[] file)
    {
        // a file cut below magic + nonce + tag is a truncated store: report it as a failed
        // decryption, not as a bad argument, so Load treats it like any tampered store
        if (file.Length < Magic.Length + NonceSize + TagSize || !IsEncrypted(file))
            throw new CryptographicException("not an encrypted history");
        // an oversized file is not a store this app wrote (the history is capped at 200 entries):
        // refuse it before the plaintext buffer below is sized from it, so unauthenticated bytes
        // never drive an allocation even when Decrypt is called directly
        if (file.Length > StoreFile.MaxStoreBytes)
            throw new CryptographicException("encrypted store is over the size cap");
        var nonce = file.AsSpan(Magic.Length, NonceSize);
        var tag = file.AsSpan(Magic.Length + NonceSize, TagSize);
        var cipher = file.AsSpan(Magic.Length + NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }

    public static string KeyPath(string dir, string fileName = "history.key") => Path.Combine(dir, fileName);

    public enum KeyKind { Missing, Machine, Password, Unreadable }

    /// <summary>How the key file reads: the data key itself when machine-unwrappable, Password when a
    /// password is needed, Unreadable when the file exists but cannot be unwrapped (another user or
    /// machine on Windows, or a corrupt file).</summary>
    public sealed record KeyRead(KeyKind Kind, byte[]? Dek);

    const string PasswordHeaderScheme = "pwd";
    const string PasswordHeaderVersion = "v1";
    const string PasswordHeaderPrefix = PasswordHeaderScheme + ":" + PasswordHeaderVersion + ":";

    public static bool IsPasswordHeader(string text) => text.StartsWith(PasswordHeaderPrefix, StringComparison.Ordinal);

    /// <summary>True when the key file in <paramref name="dir"/> is password-wrapped. The key file is a
    /// small header; a huge one is refused before it is read (treated as unreadable, i.e. not a password file).</summary>
    public static bool IsPasswordKeyFile(string dir, string fileName = "history.key") =>
        ReadKey(dir, fileName).Kind == KeyKind.Password;

    /// <summary>Exception-safe check for whether <paramref name="dir"/> has a password-wrapped key file.</summary>
    internal static bool IsPasswordProtected(string dir, string fileName = "history.key")
    {
        try { return IsPasswordKeyFile(dir, fileName); }
        catch { return false; }
    }

    internal static byte[]? TryUnwrapPasswordFile(string dir, string password, string fileName = "history.key")
    {
        try
        {
            var header = StoreFile.ReadAllTextCapped(KeyPath(dir, fileName), StoreFile.MaxStoreBytes);
            return UnwrapPassword(header, password);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static KeyRead ReadKey(string dir, string fileName = "history.key")
    {
        var path = KeyPath(dir, fileName);
        if (!File.Exists(path)) return new(KeyKind.Missing, null);
        byte[] raw;
        // the key file is a 32-byte DEK or a small wrap header; a huge one is not ours — refuse it
        // before allocating (StoreFile.MaxStoreBytes bounds the read)
        try { raw = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes); }
        catch (Exception) { return new(KeyKind.Unreadable, null); }
        if (raw.AsSpan().StartsWith("pwd:v1:"u8)) return new(KeyKind.Password, null);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // Unprotect returns "" when the DPAPI blob belongs to another user or machine
                var dek = KeyProtector.Unprotect(Encoding.UTF8.GetString(raw));
                return dek.Length == 0 ? new(KeyKind.Unreadable, null)
                    : new(KeyKind.Machine, Convert.FromBase64String(dek));
            }
            catch (Exception)
            {
                // a blob whose unwrapped plaintext is not the base64 key is unreadable, not an error
                return new(KeyKind.Unreadable, null);
            }
        }
        return raw.Length == 32 ? new(KeyKind.Machine, raw) : new(KeyKind.Unreadable, null);
    }

    /// <summary>The machine-unwrappable data key, or null. Never creates the file.</summary>
    public static byte[]? LoadKey(string dir, string fileName = "history.key") =>
        ReadKey(dir, fileName) is { Kind: KeyKind.Machine, Dek: { } dek } ? dek : null;

    /// <summary>The key-file bytes for a machine-bound wrap: DPAPI ciphertext on Windows, raw 0600 off it.</summary>
    public static byte[] MachineKeyFileBytes(byte[] dek) =>
        OperatingSystem.IsWindows()
            ? Encoding.UTF8.GetBytes(KeyProtector.Protect(Convert.ToBase64String(dek)))
            : dek;

    /// <summary>Loads the key, creating a fresh random one (and its file) when none exists yet. A
    /// password-wrapped or unreadable key file is never clobbered: null is returned instead.</summary>
    public static byte[]? LoadOrCreateKey(string dir, string fileName = "history.key")
    {
        var existing = ReadKey(dir, fileName);
        if (existing is { Kind: KeyKind.Machine, Dek: { } dek }) return dek;
        if (existing.Kind != KeyKind.Missing) return null;
        var key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(dir);
        var path = KeyPath(dir, fileName);
        // check-then-create races across processes: write a unique temp and rename WITHOUT overwrite,
        // so two racing creators cannot both win — the loser's rename throws and it adopts the winner's
        // key by re-reading, instead of holding a DEK the store is not encrypted with
        var tmp = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            // 0600 on the handle before the first byte lands — a plain WriteAllBytes would expose the raw DEK in a 0644 window
            StoreFile.WriteRestrictedBytes(tmp, MachineKeyFileBytes(key));
            File.Move(tmp, path, overwrite: false);
            StoreFile.RestrictFile(path);
            return key;
        }
        catch (IOException)
        {
            StoreFile.DeleteQuietly(tmp);
            return ReadKey(dir, fileName) is { Kind: KeyKind.Machine, Dek: { } winner } ? winner : null;
        }
    }

    // envelope wrap: the password never touches the database, it wraps the 32-byte data key, so setting
    // or changing a password rewrites only this small file, and a copied folder + the password unlocks
    // the store on any machine
    const int Pbkdf2Iterations = 600_000;
    // the unlock dialog stays open on a wrong password, so failed attempts are counted and,
    // past this cap, refused outright until the process restarts — a planted key file must
    // not get unlimited retries
    const int MaxUnlockAttempts = 10;
    static int failedUnlockAttempts;

    internal static bool IsUnlockLockedOut => Volatile.Read(ref failedUnlockAttempts) >= MaxUnlockAttempts;

    /// <summary>pwd:v1:salt:iterations:nonce:tag:wrapped — PBKDF2-SHA256 derives the KEK, AES-GCM wraps the DEK.</summary>
    public static string WrapPassword(byte[] dek, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var wrapped = new byte[dek.Length];
        using (var gcm = new AesGcm(kek, TagSize)) gcm.Encrypt(nonce, dek, wrapped, tag);
        return string.Join(':',
            PasswordHeaderScheme, PasswordHeaderVersion, Convert.ToBase64String(salt), Pbkdf2Iterations.ToString(),
            Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(wrapped));
    }

    /// <summary>The data key, or null on a wrong password (the GCM tag fails), a malformed header,
    /// or once too many unlock attempts have failed in this process (lockout until restart).</summary>
    public static byte[]? UnwrapPassword(string header, string password)
    {
        if (Volatile.Read(ref failedUnlockAttempts) >= MaxUnlockAttempts) return null;
        byte[]? dek = null;
        try
        {
            var parts = header.Split(':');
            // the KDF work factor is this build's constant, never the header's count: a crafted
            // key file must not be able to make one unlock grind for seconds of CPU, so a count
            // other than the one this build writes is rejected before any KDF work runs
            if (parts.Length == 7 && parts[0] == "pwd" && parts[1] == "v1"
                && parts[3] == Pbkdf2Iterations.ToString())
            {
                var kek = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),
                    Convert.FromBase64String(parts[2]), Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
                var wrapped = Convert.FromBase64String(parts[6]);
                dek = new byte[wrapped.Length];
                using var gcm = new AesGcm(kek, TagSize);
                gcm.Decrypt(Convert.FromBase64String(parts[4]), wrapped, Convert.FromBase64String(parts[5]), dek);
            }
        }
        catch (Exception)
        {
            dek = null;
        }
        if (dek is null) Interlocked.Increment(ref failedUnlockAttempts);
        else Interlocked.Exchange(ref failedUnlockAttempts, 0);
        return dek;
    }
}
