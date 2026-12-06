using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace codeLess.Studio
{
    /// <summary>A place to keep small secrets (never settings.json). Implementations must be thread-safe.</summary>
    public interface ISecureTokenBackend
    {
        /// <summary>Short user-facing name ("macOS Keychain", "Windows DPAPI", "Secret Service (libsecret)", "File (owner-only)").</summary>
        string Name { get; }
        /// <summary>True when the secret is protected by the OS (keychain / DPAPI / Secret Service), false for the plain file fallback.</summary>
        bool IsHardwareBacked { get; }
        bool Write(string key, string secret);
        /// <summary>The secret, or null when absent / unreadable.</summary>
        string Read(string key);
        bool Delete(string key);
    }

    /// <summary>
    /// Stores secrets by key in the OS credential store: Windows DPAPI (CurrentUser, blob in a 0600 file under the settings
    /// dir), macOS Keychain (/usr/bin/security, secret passed on stdin, never on the command line), Linux Secret Service
    /// (secret-tool, secret on stdin) with a 0600-file fallback. Set CODELESS_SECRET_STORE=file to force the file backend
    /// (tests / CI); <see cref="BackendName"/> / <see cref="IsHardwareBacked"/> tell the UI which one is in use.
    /// All calls may start a short process: call from a worker thread. Strict C# 5.
    /// </summary>
    public sealed class SecureTokenStore
    {
        public const string ServiceName = "codeLess.RymiqAI";
        public const string ForceBackendEnvVar = "CODELESS_SECRET_STORE";

        private readonly ISecureTokenBackend backend;
        private readonly string lockDirectory;
        private string lastError = "";

        public SecureTokenStore(ISecureTokenBackend backend) : this(backend, null)
        {
        }

        /// <param name="lockDirectory">Where cross-process lock files for this store live (null = the file backend's
        /// directory, else the settings directory).</param>
        public SecureTokenStore(ISecureTokenBackend backend, string lockDirectory)
        {
            if (backend == null) throw new ArgumentNullException("backend");
            this.backend = backend;
            FileSecretBackend fb = backend as FileSecretBackend;
            if (!string.IsNullOrEmpty(lockDirectory)) this.lockDirectory = lockDirectory;
            else if (fb != null) this.lockDirectory = fb.Directory;
            else this.lockDirectory = Path.Combine(DefaultDirectory(), "secrets");
        }

        public string BackendName { get { return backend.Name; } }
        public bool IsHardwareBacked { get { return backend.IsHardwareBacked; } }
        public ISecureTokenBackend Backend { get { return backend; } }
        /// <summary>Directory for cross-process lock files guarding read-modify-write of a stored secret.</summary>
        public string LockDirectory { get { return lockDirectory; } }
        /// <summary>Why the last <see cref="Set"/> failed ("" when it succeeded or gave no reason).</summary>
        public string LastError { get { lock (backend) return lastError; } }

        public bool Set(string key, string secret)
        {
            ValidateKey(key);
            if (secret == null) return Delete(key);
            try
            {
                bool ok = backend.Write(key, secret);
                lock (backend) lastError = ok ? "" : "the secret store refused the write";
                return ok;
            }
            catch (Exception ex)
            {
                lock (backend) lastError = ex.Message ?? "";
                return false;
            }
        }

        public string Get(string key)
        {
            ValidateKey(key);
            try { return backend.Read(key); }
            catch { return null; }
        }

        public bool Delete(string key)
        {
            ValidateKey(key);
            try { return backend.Delete(key); }
            catch { return false; }
        }

        private static void ValidateKey(string key)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("key");
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_') || c > 127)
                    throw new ArgumentException("Secret keys may only contain ASCII letters, digits, '.', '-' and '_'.", "key");
            }
        }

        /// <summary>Directory holding settings.json (honours CODELESS_SETTINGS_DIR).</summary>
        public static string DefaultDirectory()
        {
            try { return Path.GetDirectoryName(IdePersistentSettings.GetSettingsFilePath()); }
            catch { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "codeLess"); }
        }

        /// <summary>The platform's best backend for secrets kept under <paramref name="settingsDir"/> (null = settings dir).</summary>
        public static SecureTokenStore CreateDefault(string settingsDir)
        {
            string dir = string.IsNullOrEmpty(settingsDir) ? DefaultDirectory() : settingsDir;
            string forced = null;
            try { forced = Environment.GetEnvironmentVariable(ForceBackendEnvVar); } catch { }
            if (string.Equals(forced, "file", StringComparison.OrdinalIgnoreCase))
                return new SecureTokenStore(new FileSecretBackend(dir));
            string lockDir = Path.Combine(dir, "secrets");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return new SecureTokenStore(new DpapiSecretBackend(dir), lockDir);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && File.Exists(MacKeychainBackend.SecurityTool))
                return new SecureTokenStore(new MacKeychainBackend(ServiceName), lockDir);
            string secretTool = LinuxSecretToolBackend.FindSecretTool();
            if (secretTool != null)
                return new SecureTokenStore(new LinuxSecretToolBackend(secretTool, ServiceName, new FileSecretBackend(dir)), lockDir);
            return new SecureTokenStore(new FileSecretBackend(dir));
        }

        /// <summary>Owner-only file store (used by tests with a temp dir, and as the Linux fallback).</summary>
        public static SecureTokenStore CreateFileStore(string dir)
        {
            return new SecureTokenStore(new FileSecretBackend(dir));
        }

        internal static string EncodeSecret(string secret)
        {
            return "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(secret ?? ""));
        }

        internal static string DecodeSecret(string stored)
        {
            if (stored == null) return null;
            string s = stored.Trim();
            if (s.StartsWith("b64:", StringComparison.Ordinal))
            {
                try { return Encoding.UTF8.GetString(Convert.FromBase64String(s.Substring(4))); }
                catch { return null; }
            }
            return s;
        }

        /// <summary>Runs a tool with stdin input (secrets go here, never in argv). Returns the exit code, -1 on failure/timeout.</summary>
        internal static int RunTool(string fileName, string arguments, string stdin, int timeoutMs, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";
            Process p = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(fileName, arguments);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                p = Process.Start(psi);
                if (p == null) return -1;
                StringBuilder outSb = new StringBuilder();
                StringBuilder errSb = new StringBuilder();
                Process proc = p;
                Thread outT = new Thread(delegate() { try { outSb.Append(proc.StandardOutput.ReadToEnd()); } catch { } });
                Thread errT = new Thread(delegate() { try { errSb.Append(proc.StandardError.ReadToEnd()); } catch { } });
                outT.IsBackground = true; errT.IsBackground = true;
                outT.Start(); errT.Start();
                try
                {
                    if (!string.IsNullOrEmpty(stdin)) p.StandardInput.Write(stdin);
                    p.StandardInput.Close();
                }
                catch { }
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return -1;
                }
                outT.Join(2000); errT.Join(2000);
                stdout = outSb.ToString();
                stderr = errSb.ToString();
                return p.ExitCode;
            }
            catch
            {
                return -1;
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        // chmod(2) for targets without File.SetUnixFileMode (netstandard2.0 / net48 on Unix). glibc first, then the
        // generic "libc" name (musl / others), and libSystem on macOS.
        [DllImport("libc.so.6", EntryPoint = "chmod", SetLastError = true)]
        private static extern int chmod_glibc(byte[] path, int mode);

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int chmod_libc(byte[] path, int mode);

        [DllImport("libSystem.dylib", EntryPoint = "chmod", SetLastError = true)]
        private static extern int chmod_libsystem(byte[] path, int mode);

        /// <summary>
        /// Sets Unix permission bits (e.g. 0600 = 384, 0700 = 448). True when applied (always true on Windows, where
        /// the settings folder ACL applies). False when the mode could not be set: callers must not store secrets then.
        /// </summary>
        internal static bool TryChmod(string path, int mode)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return true;
#if NET8_0_OR_GREATER
            try
            {
                File.SetUnixFileMode(path, (UnixFileMode)mode);
                return ((int)File.GetUnixFileMode(path) & 511) == mode;
            }
            catch
            {
                return false;
            }
#else
            byte[] p = Encoding.UTF8.GetBytes(path + "\0");
            bool mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    int rc;
                    if (attempt == 0) rc = mac ? chmod_libsystem(p, mode) : chmod_glibc(p, mode);
                    else rc = chmod_libc(p, mode);
                    return rc == 0;
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                catch { return false; }
            }
            return false;
#endif
        }

        /// <summary>Back-compat wrapper (result ignored); new code uses <see cref="TryChmod"/>.</summary>
        internal static void Chmod(string path, int mode)
        {
            TryChmod(path, mode);
        }
    }

    /// <summary>The secret was not stored because it could not be protected (e.g. owner-only permissions failed).</summary>
    public sealed class SecureStoreException : IOException
    {
        public SecureStoreException(string message) : base(message) { }
    }

    /// <summary>Plain owner-only (0600, directory 0700) files: &lt;dir&gt;/secrets/&lt;key&gt;.secret. Not encrypted.</summary>
    public sealed class FileSecretBackend : ISecureTokenBackend
    {
        private readonly string dir;
        private readonly object gate = new object();

        public FileSecretBackend(string baseDir)
        {
            dir = Path.Combine(string.IsNullOrEmpty(baseDir) ? SecureTokenStore.DefaultDirectory() : baseDir, "secrets");
        }

        public string Name { get { return "File (owner-only)"; } }
        public bool IsHardwareBacked { get { return false; } }
        public string Directory { get { return dir; } }

        /// <summary>Test seam: replaces chmod (path, mode) -> applied. Null = the real <see cref="SecureTokenStore.TryChmod"/>.</summary>
        public Func<string, int, bool> PermissionSetter;

        public string PathFor(string key)
        {
            return Path.Combine(dir, key + ".secret");
        }

        public bool Write(string key, string secret)
        {
            lock (gate)
            {
                EnsureOwnerOnlyDirectory(dir, PermissionSetter);
                WriteOwnerOnly(PathFor(key), Encoding.UTF8.GetBytes(SecureTokenStore.EncodeSecret(secret)), PermissionSetter);
                return true;
            }
        }

        /// <summary>Creates <paramref name="directory"/> (0700) or tightens it; throws <see cref="SecureStoreException"/> when that fails.</summary>
        internal static void EnsureOwnerOnlyDirectory(string directory, Func<string, int, bool> chmod)
        {
            if (!System.IO.Directory.Exists(directory))
            {
#if NET8_0_OR_GREATER
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    System.IO.Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                else
                    System.IO.Directory.CreateDirectory(directory);
#else
                System.IO.Directory.CreateDirectory(directory);
#endif
            }
            bool ok = chmod != null ? chmod(directory, 448) : SecureTokenStore.TryChmod(directory, 448); // 0700
            if (!ok)
                throw new SecureStoreException("could not restrict " + directory + " to owner-only access (chmod 700 failed), so the session was not stored");
        }

        public string Read(string key)
        {
            lock (gate)
            {
                string p = PathFor(key);
                if (!File.Exists(p)) return null;
                return SecureTokenStore.DecodeSecret(File.ReadAllText(p, Encoding.UTF8));
            }
        }

        public bool Delete(string key)
        {
            lock (gate)
            {
                string p = PathFor(key);
                if (File.Exists(p)) File.Delete(p);
                return true;
            }
        }

        internal static void WriteOwnerOnly(string path, byte[] data)
        {
            WriteOwnerOnly(path, data, null);
        }

        /// <summary>
        /// Writes via a temp file created 0600 (verified before any secret byte lands in it), then renames. Throws
        /// <see cref="SecureStoreException"/> without writing anything when owner-only permissions cannot be applied.
        /// </summary>
        internal static void WriteOwnerOnly(string path, byte[] data, Func<string, int, bool> chmod)
        {
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream fs = CreateOwnerOnlyFile(tmp))
                {
                    bool ok = chmod != null ? chmod(tmp, 384) : SecureTokenStore.TryChmod(tmp, 384); // 0600
                    if (!ok)
                        throw new SecureStoreException("could not restrict " + path + " to owner-only access (chmod 600 failed), so the session was not stored");
                    fs.Write(data, 0, data.Length);
                    fs.Flush();
                }
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch { File.Copy(tmp, path, true); File.Delete(tmp); }
                }
                else
                {
                    File.Move(tmp, path);
                }
                bool final = chmod != null ? chmod(path, 384) : SecureTokenStore.TryChmod(path, 384);
                if (!final)
                {
                    try { File.Delete(path); } catch { }
                    throw new SecureStoreException("could not restrict " + path + " to owner-only access (chmod 600 failed), so the session was not stored");
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static FileStream CreateOwnerOnlyFile(string tmp)
        {
#if NET8_0_OR_GREATER
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                FileStreamOptions o = new FileStreamOptions();
                o.Mode = FileMode.CreateNew;
                o.Access = FileAccess.Write;
                o.Share = FileShare.None;
                o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                return new FileStream(tmp, o);
            }
#endif
            return new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    /// <summary>Windows DPAPI (CryptProtectData, CurrentUser scope); the encrypted blob is a 0600 file under the settings dir.</summary>
    public sealed class DpapiSecretBackend : ISecureTokenBackend
    {
        private readonly string dir;
        private readonly object gate = new object();
        // Domain separation only (not a secret): blobs from other apps of the same user don't decrypt as ours.
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("codeLess.SecureTokenStore.v1");

        public DpapiSecretBackend(string baseDir)
        {
            dir = Path.Combine(string.IsNullOrEmpty(baseDir) ? SecureTokenStore.DefaultDirectory() : baseDir, "secrets");
        }

        public string Name { get { return "Windows DPAPI"; } }
        public bool IsHardwareBacked { get { return true; } }

        private string PathFor(string key) { return Path.Combine(dir, key + ".dpapi"); }

        public bool Write(string key, string secret)
        {
            byte[] blob = Protect(Encoding.UTF8.GetBytes(secret ?? ""));
            if (blob == null) return false;
            lock (gate)
            {
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                FileSecretBackend.WriteOwnerOnly(PathFor(key), blob);
                return true;
            }
        }

        public string Read(string key)
        {
            byte[] blob;
            lock (gate)
            {
                string p = PathFor(key);
                if (!File.Exists(p)) return null;
                blob = File.ReadAllBytes(p);
            }
            byte[] plain = Unprotect(blob);
            return plain == null ? null : Encoding.UTF8.GetString(plain);
        }

        public bool Delete(string key)
        {
            lock (gate)
            {
                string p = PathFor(key);
                if (File.Exists(p)) File.Delete(p);
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string szDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] Protect(byte[] data) { return Transform(data, true); }
        private static byte[] Unprotect(byte[] data) { return Transform(data, false); }

        private static byte[] Transform(byte[] data, bool protect)
        {
            DATA_BLOB input = new DATA_BLOB();
            DATA_BLOB entropy = new DATA_BLOB();
            DATA_BLOB output = new DATA_BLOB();
            GCHandle hData = GCHandle.Alloc(data ?? new byte[0], GCHandleType.Pinned);
            GCHandle hEnt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
            try
            {
                input.cbData = data == null ? 0 : data.Length;
                input.pbData = hData.AddrOfPinnedObject();
                entropy.cbData = Entropy.Length;
                entropy.pbData = hEnt.AddrOfPinnedObject();
                bool ok = protect
                    ? CryptProtectData(ref input, "codeLess", ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output);
                if (!ok || output.pbData == IntPtr.Zero) return null;
                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero) { try { LocalFree(output.pbData); } catch { } }
                hData.Free();
                hEnt.Free();
            }
        }
    }

    /// <summary>
    /// macOS login keychain via /usr/bin/security. Writes use <c>security -i</c> with the command on stdin, so the secret
    /// never appears in the process list; it is stored base64-encoded (no quoting issues).
    /// <para>Honest limits: the item is created by /usr/bin/security, so its access list trusts that tool rather than
    /// codeLess. Any other process running as the same user can read it with <c>security find-generic-password -w</c>
    /// without a prompt. It is encrypted at rest with the login keychain, but it is NOT bound to codeLess's code
    /// signature or to the Secure Enclave, hence <see cref="IsHardwareBacked"/> is false.</para>
    /// </summary>
    public sealed class MacKeychainBackend : ISecureTokenBackend
    {
        public const string SecurityTool = "/usr/bin/security";
        private readonly string service;
        private readonly object gate = new object();

        public MacKeychainBackend(string service)
        {
            this.service = string.IsNullOrEmpty(service) ? SecureTokenStore.ServiceName : service;
        }

        public string Name { get { return "macOS Keychain (login keychain)"; } }
        /// <summary>False: readable by other same-user processes via /usr/bin/security (see the class remarks).</summary>
        public bool IsHardwareBacked { get { return false; } }

        public bool Write(string key, string secret)
        {
            string cmd = "add-generic-password -U -a " + key + " -s " + service + " -l \"codeLess Rymiq AI\" -w " + SecureTokenStore.EncodeSecret(secret).Substring(4) + "\n";
            lock (gate)
            {
                string o, e;
                int rc = SecureTokenStore.RunTool(SecurityTool, "-i", cmd, 15000, out o, out e);
                return rc == 0 && (e ?? "").IndexOf("error", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }

        public string Read(string key)
        {
            lock (gate)
            {
                string o, e;
                int rc = SecureTokenStore.RunTool(SecurityTool, "find-generic-password -a " + key + " -s " + service + " -w", null, 15000, out o, out e);
                if (rc != 0) return null;
                string v = (o ?? "").Trim();
                if (v.Length == 0) return null;
                return SecureTokenStore.DecodeSecret("b64:" + v);
            }
        }

        public bool Delete(string key)
        {
            lock (gate)
            {
                string o, e;
                int rc = SecureTokenStore.RunTool(SecurityTool, "delete-generic-password -a " + key + " -s " + service, null, 15000, out o, out e);
                return rc == 0 || rc == 44; // 44 = not found
            }
        }
    }

    /// <summary>
    /// Linux Secret Service via secret-tool (libsecret), secret on stdin. When the service is unusable (no D-Bus session,
    /// locked/no keyring) it falls back to <paramref name="fallback"/> and <see cref="Name"/> / <see cref="IsHardwareBacked"/>
    /// report the fallback.
    /// </summary>
    public sealed class LinuxSecretToolBackend : ISecureTokenBackend
    {
        private readonly string tool;
        private readonly string service;
        private readonly ISecureTokenBackend fallback;
        private readonly object gate = new object();
        private int usable = -1; // -1 unknown, 0 no, 1 yes

        public LinuxSecretToolBackend(string toolPath, string service, ISecureTokenBackend fallback)
        {
            tool = toolPath;
            this.service = string.IsNullOrEmpty(service) ? SecureTokenStore.ServiceName : service;
            this.fallback = fallback;
        }

        public static string FindSecretTool()
        {
            string[] candidates = new string[] { "/usr/bin/secret-tool", "/usr/local/bin/secret-tool", "/bin/secret-tool" };
            for (int i = 0; i < candidates.Length; i++)
                if (File.Exists(candidates[i])) return candidates[i];
            return null;
        }

        private bool Usable
        {
            get
            {
                lock (gate)
                {
                    if (usable < 0)
                    {
                        string o, e;
                        int rc = SecureTokenStore.RunTool(tool, "lookup service " + service + " account __probe__", null, 5000, out o, out e);
                        usable = (rc == 0 || (rc == 1 && string.IsNullOrWhiteSpace(e))) ? 1 : 0;
                        if (usable == 0)
                            Trace.WriteLine("codeLess: Secret Service unavailable (secret-tool exit " + rc + ": " + (e ?? "").Trim() + "); using the owner-only file store.");
                    }
                    return usable == 1 || fallback == null;
                }
            }
        }

        public string Name { get { return Usable ? "Secret Service (libsecret)" : fallback.Name; } }
        public bool IsHardwareBacked { get { return Usable ? true : fallback.IsHardwareBacked; } }

        public bool Write(string key, string secret)
        {
            if (!Usable) return fallback.Write(key, secret);
            int rc;
            string o, e;
            lock (gate)
            {
                rc = SecureTokenStore.RunTool(tool, "store --label=\"codeLess Rymiq AI\" service " + service + " account " + key,
                    SecureTokenStore.EncodeSecret(secret), 15000, out o, out e);
                if (rc == 0) return true;
            }
            // Only a Secret Service that is not there at all (no D-Bus session / no provider) moves secrets to the file
            // store for good. A transient failure (locked keyring prompt dismissed, timeout) just fails this write.
            if (fallback != null && IsServiceUnavailable(rc, e))
            {
                Trace.WriteLine("codeLess: Secret Service unavailable (secret-tool exit " + rc + ": " + (e ?? "").Trim() + "); using the owner-only file store.");
                lock (gate) usable = 0;
                return fallback.Write(key, secret);
            }
            Trace.WriteLine("codeLess: secret-tool store failed (exit " + rc + ": " + (e ?? "").Trim() + "); the secret was not saved.");
            throw new SecureStoreException("the Secret Service (secret-tool) refused to store the session" +
                (string.IsNullOrWhiteSpace(e) ? "" : ": " + e.Trim()));
        }

        /// <summary>True when secret-tool's failure means the Secret Service does not exist here (vs. a transient error).</summary>
        public static bool IsServiceUnavailable(int exitCode, string stderr)
        {
            string e = (stderr ?? "").ToLowerInvariant();
            if (e.Length == 0) return false;
            string[] markers = new string[]
            {
                "cannot autolaunch d-bus", "dbus_session_bus_address", "org.freedesktop.dbus.error.serviceunknown",
                "org.freedesktop.dbus.error.noserver", "was not provided by any .service files", "could not connect to dbus",
                "failed to connect to socket", "no such secret collection"
            };
            for (int i = 0; i < markers.Length; i++)
                if (e.IndexOf(markers[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        public string Read(string key)
        {
            if (!Usable) return fallback.Read(key);
            lock (gate)
            {
                string o, e;
                int rc = SecureTokenStore.RunTool(tool, "lookup service " + service + " account " + key, null, 15000, out o, out e);
                if (rc == 0 && !string.IsNullOrWhiteSpace(o)) return SecureTokenStore.DecodeSecret(o);
            }
            return fallback != null ? fallback.Read(key) : null;
        }

        public bool Delete(string key)
        {
            bool ok = true;
            if (Usable)
            {
                lock (gate)
                {
                    string o, e;
                    SecureTokenStore.RunTool(tool, "clear service " + service + " account " + key, null, 15000, out o, out e);
                }
            }
            if (fallback != null) ok = fallback.Delete(key);
            return ok;
        }
    }
}
