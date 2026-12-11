using Serilog;
using System.Security.Cryptography.X509Certificates;

namespace TaskEngine.Services;

/// <summary>
/// Supplies the TLS certificate to Kestrel. The certificate is parsed once per on-disk
/// change (detected via the PEM files' last-write times and sizes) and the resulting
/// <see cref="X509Certificate2"/> is reused for every TLS handshake until the files
/// change. This enables certificate rotation without an application restart: replace
/// the PEM files in place (Kubernetes secret update, rotation script, etc.) and the
/// next handshake serves the new certificate.
///
/// An initial load failure (files present but unparseable) is fatal so a misconfigured
/// certificate fails fast at startup. A reload failure (for example a half-written
/// file during rotation) keeps the previous certificate in service and is logged at
/// most once per <see cref="ReloadErrorLogThrottle"/>.
/// </summary>
public sealed class TlsCertificateProvider
{
    private static readonly TimeSpan ReloadErrorLogThrottle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OldCertificateGracePeriod = TimeSpan.FromSeconds(30);

    private readonly string _certPath;
    private readonly string _keyPath;
    private readonly object _reloadLock = new();

    private volatile X509Certificate2? _current;
    private DateTime _certLastWriteUtc;
    private long _certLength;
    private DateTime _keyLastWriteUtc;
    private long _keyLength;
    private DateTime _lastReloadErrorLoggedUtc = DateTime.MinValue;
    private bool _missingFilesWarned;

    /// <summary>
    /// True once a certificate has been loaded, i.e. the HTTPS listener should be enabled.
    /// </summary>
    public bool IsAvailable => _current is not null;

    public TlsCertificateProvider(string certPath, string keyPath)
    {
        _certPath = certPath;
        _keyPath = keyPath;
    }

    /// <summary>
    /// Performs the initial certificate load. Throws <see cref="InvalidOperationException"/>
    /// when the PEM files exist but cannot be parsed, so a misconfigured certificate fails
    /// fast at startup instead of silently degrading to HTTP-only. When the files are
    /// absent a warning is logged and the service may run HTTP-only.
    /// </summary>
    public void Initialize()
    {
        TryLoad(initial: true);
    }

    /// <summary>
    /// Returns the certificate to use for the next handshake, reloading it first if the
    /// PEM files on disk changed since the last load. Only valid after a successful
    /// <see cref="Initialize"/>. A failed reload never returns null: the previous
    /// certificate keeps being served until a good file is in place.
    /// </summary>
    public X509Certificate2 GetCertificate()
    {
        var current = _current;
        if (current is null)
        {
            throw new InvalidOperationException(
                "TlsCertificateProvider has no certificate; Initialize() did not load one.");
        }

        // Fast path: two stat() calls per handshake. That is negligible next to the TLS
        // negotiation itself, and - unlike FileSystemWatcher - it is reliable on every
        // volume type Kubernetes can mount (overlayfs, NFS, etc.), where file change
        // notifications are often dropped or delayed.
        if (FilesChanged())
        {
            TryLoad(initial: false);
            current = _current ?? current;
        }

        return current;
    }

    private bool FilesChanged()
    {
        if (!TryGetFileState(_certPath, out var certWrite, out var certLength) ||
            !TryGetFileState(_keyPath, out var keyWrite, out var keyLength))
        {
            if (!_missingFilesWarned)
            {
                _missingFilesWarned = true;
                Log.Warning(
                    "TLS certificate files no longer present (cert: {CertPath}, key: {KeyPath}); continuing to serve the last loaded certificate.",
                    _certPath, _keyPath);
            }

            return false;
        }

        // The length is compared alongside the last-write time so that rotations that
        // preserve file timestamps (rsync -a, tar extracts) are still detected when the
        // content size differs.
        return certWrite != _certLastWriteUtc || certLength != _certLength
            || keyWrite != _keyLastWriteUtc || keyLength != _keyLength;
    }

    private void TryLoad(bool initial)
    {
        lock (_reloadLock)
        {
            if (!TryGetFileState(_certPath, out var certWrite, out var certLength) ||
                !TryGetFileState(_keyPath, out var keyWrite, out var keyLength))
            {
                if (!_missingFilesWarned)
                {
                    _missingFilesWarned = true;
                    Log.Warning(
                        initial
                            ? "TLS certificate files not found (cert: {CertPath}, key: {KeyPath}). HTTPS listener will not be enabled."
                            : "TLS certificate files no longer present (cert: {CertPath}, key: {KeyPath}); continuing to serve the last loaded certificate.",
                        _certPath, _keyPath);
                }

                return;
            }

            // Nothing changed, or another thread already reloaded while we waited.
            if (_current is not null &&
                certWrite == _certLastWriteUtc && certLength == _certLength &&
                keyWrite == _keyLastWriteUtc && keyLength == _keyLength)
            {
                return;
            }

            try
            {
                var certificate = X509Certificate2.CreateFromPemFile(_certPath, _keyPath);

                var previous = _current;
                _current = certificate;
                _certLastWriteUtc = certWrite;
                _certLength = certLength;
                _keyLastWriteUtc = keyWrite;
                _keyLength = keyLength;

                Log.Information(
                    "Loaded TLS certificate '{Subject}' (valid until {NotAfter:u}) from {CertPath}.",
                    certificate.Subject, certificate.NotAfter, _certPath);

                DisposeAfterGracePeriod(previous);
            }
            catch (Exception ex)
            {
                if (initial)
                {
                    Log.Fatal(ex, "Unable to load TLS certificate from {CertPath} / {KeyPath}.", _certPath, _keyPath);
                    throw new InvalidOperationException(
                        $"Unable to load TLS certificate from '{_certPath}' and '{_keyPath}'.", ex);
                }

                // Keep serving the previous (stale but valid) certificate rather than
                // failing every handshake while a bad file sits on disk.
                if (DateTime.UtcNow - _lastReloadErrorLoggedUtc >= ReloadErrorLogThrottle)
                {
                    _lastReloadErrorLoggedUtc = DateTime.UtcNow;
                    Log.Error(ex, "TLS certificate reload failed; continuing to serve the previous certificate.");
                }
            }
        }
    }

    private static bool TryGetFileState(string path, out DateTime lastWriteUtc, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            lastWriteUtc = info.LastWriteTimeUtc;
            length = info.Length;
            return true;
        }
        catch (FileNotFoundException)
        {
            // Also covers DirectoryNotFoundException (missing CERT_DIR), which derives
            // from FileNotFoundException.
            lastWriteUtc = default;
            length = 0;
            return false;
        }
    }

    private static void DisposeAfterGracePeriod(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return;
        }

        // Kestrel may still hold references to the old certificate for handshakes
        // that are in flight; let them finish before releasing the key material.
        _ = Task.Run(async () =>
        {
            await Task.Delay(OldCertificateGracePeriod);
            certificate.Dispose();
        });
    }
}
