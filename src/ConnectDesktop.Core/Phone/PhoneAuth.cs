using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ConnectDesktop.Core.Settings;

namespace ConnectDesktop.Core.Phone;

/// <summary>
/// Autorização dos celulares: código de 6 dígitos + token aleatório (32 bytes, base64url) guardado só como hash SHA-256.
/// Thread-safe (um lock interno). Os eventos são disparados fora do lock.
/// </summary>
public sealed class PhoneAuth : IPhoneAuth
{
    private const int MaxFailures = 5;
    private const int LockSeconds = 60;
    private const int MaxNameLength = 40;
    private const string DefaultName = "Celular";
    private static readonly TimeSpan LastSeenSaveInterval = TimeSpan.FromMinutes(10);

    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _lastSeenSavedUtc = new();
    private string _code;
    private int _failures;
    private DateTime _lockedUntilUtc = DateTime.MinValue;

    public PhoneAuth(AppSettings settings, Action save)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _settings.PhoneDevices ??= new List<PhoneDeviceRecord>();
        _code = NewCode();
    }

    public event Action? Changed;

    public string CurrentCode
    {
        get { lock (_lock) return _code; }
    }

    public void RegenerateCode()
    {
        lock (_lock) _code = NewCode();
        RaiseChanged();
    }

    public (string Token, string Id)? TryPair(string code, string deviceName, IPAddress remote, out int lockedSeconds)
    {
        ArgumentNullException.ThrowIfNull(code);
        lockedSeconds = 0;
        string name = NormalizeName(deviceName);
        (string Token, string Id)? result = null;
        bool paired = false;

        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _lockedUntilUtc)
            {
                lockedSeconds = RemainingSeconds(now);
                return null;
            }

            bool match = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(_code));
            if (!match)
            {
                _failures++;
                Debug.WriteLine($"[PhoneAuth] código recusado de {remote}");
                if (_failures >= MaxFailures)
                {
                    _failures = 0;
                    _lockedUntilUtc = now.AddSeconds(LockSeconds);
                    lockedSeconds = LockSeconds;
                }
                return null;
            }

            _failures = 0;
            string token = NewToken();
            string id = Guid.NewGuid().ToString("N");
            _settings.PhoneDevices.Add(new PhoneDeviceRecord
            {
                Id = id,
                Name = name,
                TokenHash = HashToken(token),
                AuthorizedAtUtc = now,
                LastSeenUtc = now
            });
            _lastSeenSavedUtc[id] = now;
            _code = NewCode();
            SaveLocked();
            result = (token, id);
            paired = true;
        }

        if (paired) RaiseChanged();
        return result;
    }

    public PhoneDeviceInfo? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        byte[] hash = Encoding.UTF8.GetBytes(HashToken(token));

        lock (_lock)
        {
            PhoneDeviceRecord? record = _settings.PhoneDevices.FirstOrDefault(
                d => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(d.TokenHash), hash));
            if (record == null) return null;

            DateTime now = DateTime.UtcNow;
            record.LastSeenUtc = now;
            if (!_lastSeenSavedUtc.TryGetValue(record.Id, out DateTime saved) || now - saved >= LastSeenSaveInterval)
            {
                _lastSeenSavedUtc[record.Id] = now;
                SaveLocked();
            }
            return ToInfo(record);
        }
    }

    public IReadOnlyList<PhoneDeviceInfo> Devices
    {
        get
        {
            lock (_lock) return _settings.PhoneDevices.Select(ToInfo).ToList();
        }
    }

    public void Revoke(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        bool removed;
        lock (_lock)
        {
            removed = _settings.PhoneDevices.RemoveAll(d => d.Id == id) > 0;
            if (removed)
            {
                _lastSeenSavedUtc.Remove(id);
                SaveLocked();
            }
        }

        if (removed) RaiseChanged();
    }

    /// <summary>Chama a fábrica de salvamento; falha de disco só vai para o log (nunca lança).</summary>
    private void SaveLocked()
    {
        try
        {
            _save();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PhoneAuth] falha ao salvar: {ex.Message}");
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PhoneAuth] evento: {ex.Message}");
        }
    }

    private int RemainingSeconds(DateTime now)
    {
        int seconds = (int)Math.Ceiling((_lockedUntilUtc - now).TotalSeconds);
        return Math.Max(1, seconds);
    }

    private static PhoneDeviceInfo ToInfo(PhoneDeviceRecord r) =>
        new(r.Id, r.Name, r.AuthorizedAtUtc, r.LastSeenUtc);

    private static string NormalizeName(string? name)
    {
        string trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return DefaultName;
        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength] : trimmed;
    }

    private static string NewCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
