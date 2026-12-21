using System.Runtime.InteropServices;
using System.Text.Json;

namespace Guanlan.Services;

/// <summary>security.json 中保存的密钥元数据（不含明文密码或主密钥）</summary>
public sealed class SecurityMetadata
{
    public bool Enabled { get; set; }
    public int Version { get; set; } = 1;
    public string SaltPw { get; set; } = "";
    /// <summary>AES-GCM 包裹后的主密钥：nonce(12)+密文(32)+tag(16)，Base64</summary>
    public string WrappedMkPw { get; set; } = "";
    public string SaltDev { get; set; } = "";
    public string WrappedMkDev { get; set; } = "";
    /// <summary>用户个人恢复密钥（启用时随机生成、仅在启用完成时向用户显示一次）包裹的主密钥</summary>
    public string SaltRecovery { get; set; } = "";
    public string WrappedMkRecovery { get; set; } = "";
    /// <summary>开发者恢复密钥（内置、仅开发者持有）包裹的主密钥</summary>
    public string SaltDevRecovery { get; set; } = "";
    public string WrappedMkDevRecovery { get; set; } = "";
    /// <summary>由 Windows DPAPI（当前 Windows 用户）保护的的主密钥副本，用于 Windows Hello 快速解锁</summary>
    public string WrappedMkHello { get; set; } = "";
    public bool PrivacyModeWhenLocked { get; set; }
    public int KdfIterations { get; set; } = VaultCrypto.DefaultIterations;
    public int UnlockDurationMinutes { get; set; } = 10;
    public long LastTotpStepUsed { get; set; } = 0;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public sealed class SecurityOpResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public int FilesProcessed { get; set; }
    public int Errors { get; set; }
    /// <summary>启用时生成的用户个人恢复密钥（带连字符显示形式）；只在本次返回，不落盘、不保存明文，请仅在启用完成时向用户显示一次</summary>
    public string UserRecoveryKey { get; set; } = "";
}

/// <summary>敏感操作（修改密码 / 关闭加密）的身份验证方式</summary>
public enum AuthMethod
{
    /// <summary>当前应用密码</summary>
    Password,
    /// <summary>恢复密钥（个人恢复密钥或开发者恢复密钥）</summary>
    RecoveryKey,
    /// <summary>开发者验证器一次性验证码（TOTP，6 位）</summary>
    Totp
}

/// <summary>
/// 应用锁与数据加密：主密钥（MK）随机生成并用 AES-256-GCM 分别由「用户密码」「开发者 TOTP 密钥」「开发者恢复密钥」
/// 「用户个人恢复密钥（启用时随机生成并只显示一次）」派生出的 KEK 包裹。密码与恢复密钥都不以明文或可逆形式保存；
/// 解锁后 MK 仅保存在进程内存中用于加解密。
/// </summary>
public static class SecurityService
{
    private static readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static SecurityMetadata? _meta;
    private static byte[]? _mk;
    private static bool _unlocked = true;
    private static DateTime? _expiresAt;
    private static int _failed;
    private static int _failCountSinceLoad;
    private static string _pendingUnlockWarning = "";
    private static string _pendingMigratedRecovery = "";
    private static DateTime _lockoutUntilUtc = DateTime.MinValue;

    /// <summary>解锁成功（密码 / 恢复密钥 / 开发者 TOTP / Windows Hello）后触发</summary>
    public static event Action? Unlocked;
    /// <summary>界面被锁定后触发</summary>
    public static event Action? Locked;
    /// <summary>启用/关闭/修改密码/解锁时长等状态变化</summary>
    public static event Action? StateChanged;
    /// <summary>解锁失败时触发（参数为失败方式）</summary>
    public static event Action<string>? AuthFailed;

    public static string MetaPath => AppPaths.SecurityFile;

    public static void Initialize()
    {
        lock (_gate)
        {
            _meta = null;
            _mk = null;
            _failed = 0;
            _failCountSinceLoad = 0;
            _pendingUnlockWarning = "";
            _pendingMigratedRecovery = "";
            _lockoutUntilUtc = DateTime.MinValue;
            try
            {
                if (File.Exists(MetaPath))
                {
                    var m = JsonSerializer.Deserialize<SecurityMetadata>(File.ReadAllText(MetaPath), JsonOpts);
                    if (m != null && m.Enabled && !string.IsNullOrEmpty(m.WrappedMkPw) && !string.IsNullOrEmpty(m.SaltPw))
                    {
                        m.KdfIterations = Math.Max(10_000, m.KdfIterations <= 0 ? VaultCrypto.DefaultIterations : m.KdfIterations);
                        m.UnlockDurationMinutes = Math.Clamp(m.UnlockDurationMinutes <= 0 ? 10 : m.UnlockDurationMinutes, 1, 1440);
                        _meta = m;
                    }
                }
            }
            catch { _meta = null; }
            _unlocked = _meta == null || !_meta.Enabled;
            _expiresAt = _unlocked && _meta?.Enabled == true ? DateTime.Now : null;
        }
    }

    public static bool IsEnabled { get { lock (_gate) return _meta?.Enabled == true; } }
    public static bool IsUnlocked { get { lock (_gate) return _meta?.Enabled != true || _unlocked; } }
    public static bool HasKey { get { lock (_gate) return _mk != null; } }
    public static byte[]? MasterKey { get { lock (_gate) return _mk; } }
    public static int UnlockDurationMinutes { get { lock (_gate) return Math.Clamp(_meta?.UnlockDurationMinutes ?? 10, 1, 1440); } }
    public static DateTime? UnlockExpiresAt { get { lock (_gate) return _expiresAt; } }
    public static TimeSpan LockoutRemaining
    {
        get
        {
            lock (_gate)
            {
                var r = _lockoutUntilUtc - DateTime.UtcNow;
                return r > TimeSpan.Zero ? r : TimeSpan.Zero;
            }
        }
    }
    public static string DeveloperSecretBase32 => DeveloperKey.SecretBase32;
    public static string DeveloperOtpAuthUri => DeveloperKey.OtpAuthUri;

    private static void WriteMeta(SecurityMetadata meta)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MetaPath)!);
        string tmp = MetaPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(meta, JsonOpts), new System.Text.UTF8Encoding(false));
        File.Move(tmp, MetaPath, true);
    }

    private static byte[]? UnwrapWithPasswordLocked(string password, SecurityMetadata m)
    {
        try
        {
            var salt = Convert.FromBase64String(m.SaltPw);
            var kek = VaultCrypto.DeriveKey(password ?? "", salt, m.KdfIterations);
            return VaultCrypto.UnwrapKey(kek, Convert.FromBase64String(m.WrappedMkPw));
        }
        catch { return null; }
    }

    private static void AppendAlertLogLocked(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.SecurityAlertsFile)!);
            File.AppendAllText(AppPaths.SecurityAlertsFile, line + Environment.NewLine, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private static void RecordFailureLocked(string method)
    {
        _failed++;
        _failCountSinceLoad++;
        bool lockedOut = false;
        if (_failed >= 5)
        {
            _lockoutUntilUtc = DateTime.UtcNow.AddSeconds(30);
            _failed = 0;
            lockedOut = true;
        }
        AppendAlertLogLocked($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 解锁失败：{method}（本次运行累计 {_failCountSinceLoad} 次）" + (lockedOut ? "，已触发 30 秒锁定" : ""));
        var handler = AuthFailed;
        if (handler != null)
        {
            string m = method;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { handler(m); } catch { } });
        }
    }

    private static void BeginUnlockedLocked(byte[] mk)
    {
        _mk = mk;
        _unlocked = true;
        _expiresAt = DateTime.Now.AddMinutes(Math.Clamp(_meta?.UnlockDurationMinutes ?? 10, 1, 1440));
        _failed = 0;
        _lockoutUntilUtc = DateTime.MinValue;
        if (_failCountSinceLoad > 0)
            _pendingUnlockWarning = $"解锁前共有 {_failCountSinceLoad} 次失败尝试，已记录到 数据\\security_alerts.log。如非本人操作，请更换密码并检查电脑安全。";
        else
            _pendingUnlockWarning = "";
        _failCountSinceLoad = 0;
        // 旧数据没有 Windows Hello 用的 DPAPI 主密钥副本时，解锁后补写
        if (_meta != null && string.IsNullOrEmpty(_meta.WrappedMkHello))
        {
            try
            {
                var hello = Dpapi.Protect(mk);
                if (hello != null) { _meta.WrappedMkHello = Convert.ToBase64String(hello); WriteMeta(_meta); }
            }
            catch { }
        }
    }

    /// <summary>取走并清空“解锁前的失败尝试”提示（用于解锁后提醒用户）</summary>
    public static string ConsumeUnlockWarning()
    {
        lock (_gate)
        {
            var s = _pendingUnlockWarning;
            _pendingUnlockWarning = "";
            return s;
        }
    }

    /// <summary>取走并清空“旧版本应用锁升级后生成的个人恢复密钥”（仅本次返回，用于向用户一次性展示）</summary>
    public static string ConsumeMigratedRecoveryKey()
    {
        lock (_gate)
        {
            var s = _pendingMigratedRecovery;
            _pendingMigratedRecovery = "";
            return s;
        }
    }

    /// <summary>
    /// 旧版本（Version 1）应用锁数据升级：旧版把开发者恢复密钥的包裹存放在 SaltRecovery/WrappedMkRecovery 且没有个人恢复密钥。
    /// 用户用密码成功解锁后，补写独立的开发者恢复密钥包裹，并随机生成个人恢复密钥包裹主密钥；返回个人恢复密钥（仅本次，用于显示一次）。
    /// </summary>
    private static string MigrateLegacyRecoveryLocked(byte[] mk, SecurityMetadata m)
    {
        if (m.Version >= 2 && !string.IsNullOrEmpty(m.SaltDevRecovery) && !string.IsNullOrEmpty(m.WrappedMkDevRecovery)) return "";
        try
        {
            string userRaw = DeveloperKey.GenerateUserRecoveryKeyRaw();
            var saltDev = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
            var kekDev = VaultCrypto.DeriveKey(DeveloperKey.DevRecoveryKeyRaw, saltDev, m.KdfIterations);
            var saltUser = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
            var kekUser = VaultCrypto.DeriveKey(userRaw, saltUser, m.KdfIterations);
            m.SaltDevRecovery = Convert.ToBase64String(saltDev);
            m.WrappedMkDevRecovery = Convert.ToBase64String(VaultCrypto.WrapKey(kekDev, mk));
            m.SaltRecovery = Convert.ToBase64String(saltUser);
            m.WrappedMkRecovery = Convert.ToBase64String(VaultCrypto.WrapKey(kekUser, mk));
            m.Version = 2;
            WriteMeta(m);
            return DeveloperKey.FormatRecoveryKey(userRaw);
        }
        catch { return ""; }
    }

    /// <summary>Windows DPAPI（当前 Windows 用户）：用于保护 Windows Hello 快速解锁所需的主密钥副本</summary>
    private static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB { public int cbData; public IntPtr pbData; }
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[]? Protect(byte[] data)
        {
            IntPtr inPtr = IntPtr.Zero;
            DATA_BLOB outBlob = default;
            try
            {
                inPtr = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data, 0, inPtr, data.Length);
                var inBlob = new DATA_BLOB { cbData = data.Length, pbData = inPtr };
                if (!CryptProtectData(ref inBlob, "GuanlanVigil-HelloKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outBlob)) return null;
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            catch { return null; }
            finally
            {
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        public static byte[]? Unprotect(byte[] data)
        {
            IntPtr inPtr = IntPtr.Zero;
            DATA_BLOB outBlob = default;
            try
            {
                inPtr = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data, 0, inPtr, data.Length);
                var inBlob = new DATA_BLOB { cbData = data.Length, pbData = inPtr };
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outBlob)) return null;
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            catch { return null; }
            finally
            {
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }

    public static bool HasHelloUnlock { get { lock (_gate) return _meta?.Enabled == true && !string.IsNullOrEmpty(_meta.WrappedMkHello); } }

    public static bool PrivacyModeWhenLocked
    {
        get { lock (_gate) return _meta?.PrivacyModeWhenLocked == true; }
        set
        {
            lock (_gate)
            {
                if (_meta == null) return;
                _meta.PrivacyModeWhenLocked = value;
                try { WriteMeta(_meta); } catch { }
            }
            StateChanged?.Invoke();
        }
    }

    // ---------------- 启用 / 修改 / 关闭 ----------------

    /// <summary>启用应用锁与全量加密：生成随机主密钥并包裹，随后加密已有全部数据与媒体文件</summary>
    public static Task<SecurityOpResult> EnableAsync(string password, int unlockDurationMinutes, bool privacyMode = false)
    {
        return Task.Run(() =>
        {
            try
            {
                byte[] mk;
                string userRecoveryRaw;
                lock (_gate)
                {
                    if (_meta?.Enabled == true)
                        return new SecurityOpResult { Ok = false, Message = "安全锁已经启用。" };
                    if (string.IsNullOrEmpty(password) || password.Length < 6)
                        return new SecurityOpResult { Ok = false, Message = "密码长度至少 6 位。" };
                    int iter = VaultCrypto.DefaultIterations;
                    mk = VaultCrypto.RandomBytes(32);
                    userRecoveryRaw = DeveloperKey.GenerateUserRecoveryKeyRaw();
                    var saltPw = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var saltDev = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var saltRec = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var saltDevRec = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var kekPw = VaultCrypto.DeriveKey(password, saltPw, iter);
                    var kekDev = VaultCrypto.DeriveKeyFromSecret(DeveloperKey.GetSecretBytes(), saltDev, iter);
                    // 用户个人恢复密钥：随机生成，KEK 直接由该恢复密钥经 PBKDF2 派生
                    var kekRec = VaultCrypto.DeriveKey(userRecoveryRaw, saltRec, iter);
                    // 开发者恢复密钥：内置、仅开发者持有，用于用户遗失密码与个人恢复密钥时应急解锁
                    var kekDevRec = VaultCrypto.DeriveKey(DeveloperKey.DevRecoveryKeyRaw, saltDevRec, iter);
                    var meta = new SecurityMetadata
                    {
                        Enabled = true,
                        Version = 2,
                        SaltPw = Convert.ToBase64String(saltPw),
                        WrappedMkPw = Convert.ToBase64String(VaultCrypto.WrapKey(kekPw, mk)),
                        SaltDev = Convert.ToBase64String(saltDev),
                        WrappedMkDev = Convert.ToBase64String(VaultCrypto.WrapKey(kekDev, mk)),
                        SaltRecovery = Convert.ToBase64String(saltRec),
                        WrappedMkRecovery = Convert.ToBase64String(VaultCrypto.WrapKey(kekRec, mk)),
                        SaltDevRecovery = Convert.ToBase64String(saltDevRec),
                        WrappedMkDevRecovery = Convert.ToBase64String(VaultCrypto.WrapKey(kekDevRec, mk)),
                        WrappedMkHello = Convert.ToBase64String(Dpapi.Protect(mk) ?? Array.Empty<byte>()),
                        PrivacyModeWhenLocked = privacyMode,
                        KdfIterations = iter,
                        UnlockDurationMinutes = Math.Clamp(unlockDurationMinutes, 1, 1440),
                        CreatedAt = DateTime.Now
                    };
                    WriteMeta(meta);
                    _meta = meta;
                    _mk = mk;
                    _unlocked = true;
                    _expiresAt = DateTime.Now.AddMinutes(meta.UnlockDurationMinutes);
                    _failed = 0;
                    _lockoutUntilUtc = DateTime.MinValue;
                }
                var (processed, errors) = TransformAllFiles(mk, encrypt: true);
                StateChanged?.Invoke();
                return new SecurityOpResult
                {
                    Ok = true,
                    FilesProcessed = processed,
                    Errors = errors,
                    UserRecoveryKey = DeveloperKey.FormatRecoveryKey(userRecoveryRaw),
                    Message = errors > 0
                        ? $"已启用应用锁并加密 {processed} 个已有文件，但有 {errors} 个文件加密失败（仍为明文），请检查文件是否被占用。"
                        : $"已启用应用锁，并加密 {processed} 个已有文件。"
                };
            }
            catch (Exception ex)
            {
                return new SecurityOpResult { Ok = false, Message = "启用安全锁失败：" + ex.Message };
            }
        });
    }

    /// <summary>验证密码是否正确（不会改变解锁状态）</summary>
    public static bool VerifyPassword(string password)
    {
        lock (_gate)
        {
            if (_meta?.Enabled != true) return true;
            return UnwrapWithPasswordLocked(password, _meta) != null;
        }
    }

    private static bool MatchesCurrentKeyLocked(byte[] mk) =>
        _mk == null || System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(mk, _mk);

    private static byte[]? TryUnwrapWithRecoveryKeyLocked(string? recoveryKey, SecurityMetadata m, out bool isDevKey, out bool formatOk)
    {
        isDevKey = false;
        formatOk = false;
        string input = DeveloperKey.NormalizeRecoveryKey(recoveryKey);
        if (input.Length != 25 || input.Any(c => !((c >= 'A' && c <= 'Z') || (c >= '2' && c <= '7')))) return null;
        formatOk = true;
        isDevKey = DeveloperKey.IsDeveloperRecoveryKey(input);
        if (isDevKey)
        {
            // ① 新版本：独立的开发者恢复密钥包裹
            var devMk = TryUnwrapKeyLocked(DeveloperKey.DevRecoveryKeyRaw, m.SaltDevRecovery, m.WrappedMkDevRecovery, m);
            // ② 旧版本兼容：开发者恢复密钥的包裹保存在 SaltRecovery/WrappedMkRecovery 中
            if (devMk == null && string.IsNullOrEmpty(m.SaltDevRecovery))
                devMk = TryUnwrapKeyLocked(DeveloperKey.DevRecoveryKeyRaw, m.SaltRecovery, m.WrappedMkRecovery, m);
            return devMk;
        }
        // ③ 用户个人恢复密钥
        return TryUnwrapKeyLocked(input, m.SaltRecovery, m.WrappedMkRecovery, m);
    }

    private static long FindMatchingTotpStepLocked(string? code)
    {
        string digits = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length != 6) return -1;
        var secret = DeveloperKey.GetSecretBytes();
        var now = DateTime.UtcNow;
        for (int offset = -1; offset <= 1; offset++)
        {
            long step = (long)Math.Floor((now - DateTime.UnixEpoch).TotalSeconds / Totp.StepSeconds) + offset;
            var expected = Totp.Hotp(secret, step);
            if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(digits)))
                return step;
        }
        return -1;
    }

    /// <summary>
    /// 验证敏感操作的凭据（当前密码 / 恢复密钥 / 开发者 TOTP 验证码）。失败会计入失败次数、安全告警日志并可能触发 30 秒锁定；
    /// 开发者验证码验证成功后会记录已使用步骤，防止同一验证码被重复使用。
    /// </summary>
    private static bool TryVerifyCredentialLocked(AuthMethod method, string? credential, out string error, out byte[]? verifiedMk)
    {
        error = "";
        verifiedMk = null;
        if (_meta?.Enabled != true) return true;
        var wait = _lockoutUntilUtc - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            error = $"尝试次数过多，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。";
            return false;
        }
        switch (method)
        {
            case AuthMethod.Password:
            {
                var mk = UnwrapWithPasswordLocked(credential ?? "", _meta);
                if (mk == null || !MatchesCurrentKeyLocked(mk))
                {
                    RecordFailureLocked("密码");
                    error = _lockoutUntilUtc > DateTime.UtcNow ? "密码不正确，已连续失败 5 次，请 30 秒后重试。" : "当前密码不正确，请重试。";
                    return false;
                }
                verifiedMk = mk;
                return true;
            }
            case AuthMethod.RecoveryKey:
            {
                var mk = TryUnwrapWithRecoveryKeyLocked(credential, _meta, out bool isDevKey, out bool formatOk);
                if (!formatOk)
                {
                    RecordFailureLocked("恢复密钥");
                    error = _lockoutUntilUtc > DateTime.UtcNow
                        ? "恢复密钥格式不正确，已连续失败 5 次，请 30 秒后重试。"
                        : "恢复密钥格式不正确：应为 25 位字母数字（仅含 A–Z 与 2–7，连字符/空格可忽略）。";
                    return false;
                }
                if (mk == null || !MatchesCurrentKeyLocked(mk))
                {
                    RecordFailureLocked("恢复密钥");
                    error = _lockoutUntilUtc > DateTime.UtcNow
                        ? "恢复密钥不正确，已连续失败 5 次，请 30 秒后重试。"
                        : isDevKey ? "开发者恢复密钥无法验证当前数据。" : "恢复密钥不正确，请确认输入的是启用应用锁时显示的个人恢复密钥。";
                    return false;
                }
                verifiedMk = mk;
                return true;
            }
            default: // Totp
            {
                long matchedStep = FindMatchingTotpStepLocked(credential);
                if (matchedStep < 0)
                {
                    RecordFailureLocked("开发者验证码");
                    error = _lockoutUntilUtc > DateTime.UtcNow ? "一次性验证码不正确，已连续失败 5 次，请 30 秒后重试。" : "一次性验证码不正确或已过期，请输入身份验证器当前显示的 6 位数字。";
                    return false;
                }
                if (matchedStep <= _meta.LastTotpStepUsed)
                {
                    error = "该一次性验证码已经使用过，请等待身份验证器生成下一个验证码后再试。";
                    return false;
                }
                byte[]? mk = null;
                try
                {
                    var secret = DeveloperKey.GetSecretBytes();
                    var salt = Convert.FromBase64String(_meta.SaltDev);
                    var kek = VaultCrypto.DeriveKeyFromSecret(secret, salt, _meta.KdfIterations);
                    mk = VaultCrypto.UnwrapKey(kek, Convert.FromBase64String(_meta.WrappedMkDev));
                }
                catch { mk = null; }
                if (mk == null || !MatchesCurrentKeyLocked(mk))
                {
                    RecordFailureLocked("开发者验证码");
                    error = "开发者验证码无法验证当前数据。";
                    return false;
                }
                _meta.LastTotpStepUsed = matchedStep;
                try { WriteMeta(_meta); } catch { }
                verifiedMk = mk;
                return true;
            }
        }
    }

    /// <summary>验证敏感操作的身份凭据（当前密码 / 恢复密钥 / 开发者验证码），不改变锁定状态；成功时返回 true</summary>
    public static bool VerifyCredential(AuthMethod method, string? credential, out string error)
    {
        lock (_gate)
        {
            if (_meta?.Enabled != true) { error = ""; return true; }
            return TryVerifyCredentialLocked(method, credential, out error, out _);
        }
    }

    /// <summary>修改密码（需通过身份验证：当前密码 / 恢复密钥 / 开发者验证码；验证失败不会修改密码）</summary>
    public static Task<SecurityOpResult> ChangePasswordWithAuthAsync(AuthMethod method, string? credential, string newPassword)
    {
        return Task.Run(() =>
        {
            lock (_gate)
            {
                if (_meta?.Enabled != true) return new SecurityOpResult { Ok = false, Message = "安全锁尚未启用。" };
                if (_mk == null) return new SecurityOpResult { Ok = false, Message = "请先解锁后再修改密码。" };
                if (!TryVerifyCredentialLocked(method, credential, out string authError, out _))
                    return new SecurityOpResult { Ok = false, Message = "身份验证失败：" + authError };
                if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 6)
                    return new SecurityOpResult { Ok = false, Message = "新密码长度至少 6 位。" };
                try
                {
                    var saltPw = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var kekPw = VaultCrypto.DeriveKey(newPassword, saltPw, _meta.KdfIterations);
                    _meta.SaltPw = Convert.ToBase64String(saltPw);
                    _meta.WrappedMkPw = Convert.ToBase64String(VaultCrypto.WrapKey(kekPw, _mk));
                    WriteMeta(_meta);
                    StateChanged?.Invoke();
                    return new SecurityOpResult { Ok = true, Message = "密码已修改，数据无需重新加密。" };
                }
                catch (Exception ex)
                {
                    return new SecurityOpResult { Ok = false, Message = "修改密码失败：" + ex.Message };
                }
            }
        });
    }

    public static Task<SecurityOpResult> ChangePasswordAsync(string newPassword)
    {
        return Task.Run(() =>
        {
            lock (_gate)
            {
                if (_meta?.Enabled != true) return new SecurityOpResult { Ok = false, Message = "安全锁尚未启用。" };
                if (_mk == null) return new SecurityOpResult { Ok = false, Message = "请先解锁后再修改密码。" };
                if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 6)
                    return new SecurityOpResult { Ok = false, Message = "新密码长度至少 6 位。" };
                try
                {
                    var saltPw = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
                    var kekPw = VaultCrypto.DeriveKey(newPassword, saltPw, _meta.KdfIterations);
                    _meta.SaltPw = Convert.ToBase64String(saltPw);
                    _meta.WrappedMkPw = Convert.ToBase64String(VaultCrypto.WrapKey(kekPw, _mk));
                    WriteMeta(_meta);
                    StateChanged?.Invoke();
                    return new SecurityOpResult { Ok = true, Message = "密码已修改，数据无需重新加密。" };
                }
                catch (Exception ex)
                {
                    return new SecurityOpResult { Ok = false, Message = "修改密码失败：" + ex.Message };
                }
            }
        });
    }

    public static Task<SecurityOpResult> DisableAsync(string currentPassword) => DisableAsync(AuthMethod.Password, currentPassword);

    /// <summary>关闭应用锁并解密全部文件（需通过身份验证：当前密码 / 恢复密钥 / 开发者验证码；验证失败不会关闭加密）</summary>
    public static Task<SecurityOpResult> DisableAsync(AuthMethod method, string? credential)
    {
        return Task.Run(() =>
        {
            byte[]? mk;
            lock (_gate)
            {
                if (_meta?.Enabled != true) return new SecurityOpResult { Ok = false, Message = "安全锁尚未启用。" };
                if (!TryVerifyCredentialLocked(method, credential, out string authError, out _))
                    return new SecurityOpResult { Ok = false, Message = "身份验证失败：" + authError };
                mk = _mk;
                if (mk == null) return new SecurityOpResult { Ok = false, Message = "主密钥不在内存中，请先解锁。" };
            }
            var (processed, errors) = TransformAllFiles(mk, encrypt: false);
            if (errors > 0)
            {
                return new SecurityOpResult
                {
                    Ok = false,
                    FilesProcessed = processed,
                    Errors = errors,
                    Message = $"有 {errors} 个文件解密失败，已保持加密状态（成功解密 {processed} 个）。请关闭占用这些文件的程序后重试。"
                };
            }
            lock (_gate)
            {
                try { if (File.Exists(MetaPath)) File.Delete(MetaPath); } catch { }
                _meta = null;
                _mk = null;
                _unlocked = true;
                _expiresAt = null;
                _failed = 0;
                _lockoutUntilUtc = DateTime.MinValue;
            }
            StateChanged?.Invoke();
            return new SecurityOpResult { Ok = true, FilesProcessed = processed, Message = $"已关闭应用锁并解密 {processed} 个文件，后续新文件将以普通格式保存。" };
        });
    }

    /// <summary>修改解锁有效时长（分钟，1–1440）；已启用时当前解锁会话也会按新时长顺延</summary>
    public static void SetUnlockDuration(int minutes)
    {
        int m = Math.Clamp(minutes, 1, 1440);
        lock (_gate)
        {
            if (_meta == null) return;
            _meta.UnlockDurationMinutes = m;
            try { WriteMeta(_meta); } catch { }
            if (_unlocked) _expiresAt = DateTime.Now.AddMinutes(m);
        }
        StateChanged?.Invoke();
    }

    // ---------------- 解锁 ----------------

    public static bool UnlockWithPassword(string password, out string error)
    {
        error = "";
        byte[]? mk;
        lock (_gate)
        {
            if (_meta?.Enabled != true) return true;
            var wait = _lockoutUntilUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                error = $"尝试次数过多，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。";
                return false;
            }
            mk = UnwrapWithPasswordLocked(password ?? "", _meta);
            if (mk == null)
            {
                RecordFailureLocked("密码");
                error = _lockoutUntilUtc > DateTime.UtcNow ? "密码不正确，已连续失败 5 次，请 30 秒后重试。" : "密码不正确，请重试。";
                return false;
            }
            // 旧版本应用锁数据：密码解锁成功后升级并生成个人恢复密钥（仅在本次解锁后显示一次）
            string migrated = MigrateLegacyRecoveryLocked(mk, _meta);
            if (!string.IsNullOrEmpty(migrated)) _pendingMigratedRecovery = migrated;
            BeginUnlockedLocked(mk);
        }
        Unlocked?.Invoke();
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>尝试用某个密码/密钥 + 包裹数据解开主密钥</summary>
    private static byte[]? TryUnwrapKeyLocked(string secret, string? saltB64, string? wrappedB64, SecurityMetadata m)
    {
        try
        {
            if (string.IsNullOrEmpty(saltB64) || string.IsNullOrEmpty(wrappedB64)) return null;
            var salt = Convert.FromBase64String(saltB64);
            var kek = VaultCrypto.DeriveKey(secret, salt, m.KdfIterations);
            return VaultCrypto.UnwrapKey(kek, Convert.FromBase64String(wrappedB64));
        }
        catch { return null; }
    }

    /// <summary>
    /// 恢复密钥解锁：同时支持「用户个人恢复密钥」（启用时随机生成并只显示一次）与「开发者恢复密钥」（内置、仅开发者持有）。
    /// 同时兼容旧版本数据（旧版把开发者恢复密钥的包裹保存在 SaltRecovery/WrappedMkRecovery 中）。
    /// </summary>
    public static bool UnlockWithRecoveryKey(string? recoveryKey, out string error)
    {
        error = "";
        byte[]? mk = null;
        lock (_gate)
        {
            if (_meta?.Enabled != true) return true;
            var wait = _lockoutUntilUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                error = $"尝试次数过多，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。";
                return false;
            }
            string input = DeveloperKey.NormalizeRecoveryKey(recoveryKey);
            if (input.Length != 25 || input.Any(c => !((c >= 'A' && c <= 'Z') || (c >= '2' && c <= '7'))))
            {
                RecordFailureLocked("恢复密钥");
                error = _lockoutUntilUtc > DateTime.UtcNow
                    ? "恢复密钥格式不正确，已连续失败 5 次，请 30 秒后重试。"
                    : "恢复密钥格式不正确：应为 25 位字母数字（仅含 A–Z 与 2–7，连字符/空格可忽略）。";
                return false;
            }
            bool isDevKey = DeveloperKey.IsDeveloperRecoveryKey(input);
            if (isDevKey)
            {
                // ① 新版本：独立的开发者恢复密钥包裹
                mk = TryUnwrapKeyLocked(DeveloperKey.DevRecoveryKeyRaw, _meta.SaltDevRecovery, _meta.WrappedMkDevRecovery, _meta);
                // ② 旧版本兼容：开发者恢复密钥的包裹保存在 SaltRecovery/WrappedMkRecovery 中
                if (mk == null && string.IsNullOrEmpty(_meta.SaltDevRecovery))
                    mk = TryUnwrapKeyLocked(DeveloperKey.DevRecoveryKeyRaw, _meta.SaltRecovery, _meta.WrappedMkRecovery, _meta);
            }
            else
            {
                // ③ 用户个人恢复密钥（随机生成，仅在启用完成时显示一次；服务端只保存其包裹后的主密钥）
                mk = TryUnwrapKeyLocked(input, _meta.SaltRecovery, _meta.WrappedMkRecovery, _meta);
            }
            if (mk == null)
            {
                RecordFailureLocked("恢复密钥");
                error = _lockoutUntilUtc > DateTime.UtcNow
                    ? "恢复密钥不正确，已连续失败 5 次，请 30 秒后重试。"
                    : isDevKey ? "开发者恢复密钥无法解锁当前数据，请确认数据未被替换。" : "恢复密钥不正确，请确认输入的是启用应用锁时显示的那一把 25 位恢复密钥。";
                return false;
            }
            BeginUnlockedLocked(mk);
        }
        Unlocked?.Invoke();
        StateChanged?.Invoke();
        return true;
    }

    public static bool UnlockWithTotp(string? code, out string error)
    {
        error = "";
        byte[]? mk = null;
        lock (_gate)
        {
            if (_meta?.Enabled != true) return true;
            var wait = _lockoutUntilUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                error = $"尝试次数过多，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。";
                return false;
            }
            var secret = DeveloperKey.GetSecretBytes();
            var now = DateTime.UtcNow;
            long matchedStep = -1;
            for (int offset = -1; offset <= 1; offset++)
            {
                long step = (long)Math.Floor((now - DateTime.UnixEpoch).TotalSeconds / Totp.StepSeconds) + offset;
                var expected = Totp.Hotp(secret, step);
                var digits = new string((code ?? "").Where(char.IsDigit).ToArray());
                if (digits.Length == 6 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(digits)))
                {
                    matchedStep = step;
                    break;
                }
            }
            if (matchedStep < 0)
            {
                RecordFailureLocked("开发者验证码");
                error = _lockoutUntilUtc > DateTime.UtcNow ? "一次性验证码不正确，已连续失败 5 次，请 30 秒后重试。" : "一次性验证码不正确或已过期，请输入身份验证器当前显示的 6 位数字。";
                return false;
            }
            if (matchedStep <= _meta.LastTotpStepUsed)
            {
                error = "该一次性验证码已经使用过，请等待身份验证器生成下一个验证码后再试。";
                return false;
            }
            try
            {
                var salt = Convert.FromBase64String(_meta.SaltDev);
                var kek = VaultCrypto.DeriveKeyFromSecret(secret, salt, _meta.KdfIterations);
                mk = VaultCrypto.UnwrapKey(kek, Convert.FromBase64String(_meta.WrappedMkDev));
            }
            catch { mk = null; }
            if (mk == null)
            {
                error = "开发者密钥无法解锁当前数据（可能是在旧版本中启用）。";
                return false;
            }
            _meta.LastTotpStepUsed = matchedStep;
            try { WriteMeta(_meta); } catch { }
            BeginUnlockedLocked(mk);
        }
        Unlocked?.Invoke();
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Windows Hello 验证通过后调用：解开由 DPAPI 保护的主密钥副本并进入解锁状态</summary>
    public static bool UnlockWithWindowsHello(out string error)
    {
        error = "";
        byte[]? mk = null;
        lock (_gate)
        {
            if (_meta?.Enabled != true) return true;
            var wait = _lockoutUntilUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                error = $"尝试次数过多，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。";
                return false;
            }
            if (string.IsNullOrEmpty(_meta.WrappedMkHello))
            {
                error = "尚未配置 Windows Hello 快速解锁，请先使用密码/恢复密钥/开发者验证码解锁一次。";
                return false;
            }
            try
            {
                var prot = Convert.FromBase64String(_meta.WrappedMkHello);
                mk = Dpapi.Unprotect(prot);
            }
            catch { mk = null; }
            if (mk == null || mk.Length != VaultCrypto.KeySize)
            {
                RecordFailureLocked("Windows Hello");
                error = "Windows Hello 快速解锁失败（可能更换了 Windows 账户或设备），请使用密码解锁。";
                return false;
            }
            BeginUnlockedLocked(mk);
        }
        Unlocked?.Invoke();
        StateChanged?.Invoke();
        return true;
    }

    // ---------------- 锁定 ----------------

    /// <summary>锁定界面（保留内存中的主密钥以便后台监控继续加密保存；退出程序后主密钥消失）</summary>
    public static void LockUi()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_meta?.Enabled != true || !_unlocked) return;
            _unlocked = false;
            _expiresAt = null;
            changed = true;
        }
        if (changed)
        {
            try { SecureFiles.CleanupTempFiles(); } catch { }
            Locked?.Invoke();
            StateChanged?.Invoke();
        }
    }

    /// <summary>检查是否已到自动锁定时间；返回 true 表示本次触发了锁定</summary>
    public static bool CheckAutoLock()
    {
        bool shouldLock = false;
        lock (_gate)
        {
            if (_meta?.Enabled == true && _unlocked && _expiresAt.HasValue && DateTime.Now >= _expiresAt.Value)
                shouldLock = true;
        }
        if (shouldLock)
        {
            LockUi();
            return true;
        }
        return false;
    }

    /// <summary>程序退出前清除内存中的主密钥</summary>
    public static void ClearKeyOnExit()
    {
        lock (_gate)
        {
            if (_mk != null) { Array.Clear(_mk, 0, _mk.Length); _mk = null; }
            _unlocked = false;
            _expiresAt = null;
        }
    }

    /// <summary>刷新解锁期限（用户继续操作时可选调用；目前未使用滑动续期）</summary>
    public static void ExtendUnlock()
    {
        lock (_gate)
        {
            if (_meta?.Enabled == true && _unlocked)
                _expiresAt = DateTime.Now.AddMinutes(Math.Clamp(_meta.UnlockDurationMinutes, 1, 1440));
        }
    }

    // ---------------- 文件批量加解密 ----------------

    private static IEnumerable<string> EnumerateManagedFiles()
    {
        var roots = new[] { AppPaths.DataDir, AppPaths.ShotsDir, AppPaths.VideosDir, AppPaths.CameraRootDir, AppPaths.LiveRootDir };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories); }
            catch { continue; }
            foreach (var f in files)
            {
                if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(MetaPath), StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileName(f);
                if (string.Equals(name, "security_alerts.log", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".")) continue;
                yield return f;
            }
        }
    }

    private static (int processed, int errors) TransformAllFiles(byte[] mk, bool encrypt)
    {
        int processed = 0, errors = 0;
        foreach (var f in EnumerateManagedFiles())
        {
            try
            {
                bool isEnc = VaultCrypto.HasMagic(f);
                if (encrypt)
                {
                    if (isEnc) continue;
                    VaultCrypto.EncryptFileInPlace(f, mk);
                    processed++;
                }
                else
                {
                    if (!isEnc) continue;
                    VaultCrypto.DecryptFileInPlace(f, mk);
                    processed++;
                }
            }
            catch { errors++; }
        }
        return (processed, errors);
    }
}
