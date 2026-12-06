using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace codeLess.Studio
{
    /// <summary>
    /// A lock shared by every codeLess process of this user for one secret (e.g. the Rymiq AI session, whose refresh
    /// token rotates on use: two processes refreshing with the same token would make the server revoke the session).
    /// Windows: a named mutex ("Local\" namespace, name derived from the user, the lock directory and the key).
    /// macOS / Linux: an exclusive lock file (FileShare.None = flock) in the token store directory, retried with short
    /// sleeps. Release with Dispose ON THE SAME THREAD that acquired it (mutexes have thread affinity). Strict C# 5.
    /// </summary>
    public sealed class CrossProcessLock : IDisposable
    {
        public const int DefaultTimeoutMs = 10000;
        private const int RetrySleepMs = 25;

        private Mutex mutex;
        private FileStream lockFile;
        private int released;

        private CrossProcessLock() { }

        /// <summary>
        /// Acquires the lock for <paramref name="key"/> in <paramref name="lockDirectory"/>. Returns null after
        /// <paramref name="timeoutMs"/> (the caller decides what to do; nothing was acquired).
        /// </summary>
        public static CrossProcessLock TryAcquire(string lockDirectory, string key, int timeoutMs)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("key");
            int timeout = Math.Max(0, timeoutMs);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return TryAcquireMutex(MutexName(lockDirectory, key), timeout);
            return TryAcquireFile(lockDirectory, key, timeout);
        }

        /// <summary>"Local\codeLess.lock.&lt;hash of user|dir|key&gt;" (no path characters, per user and store).</summary>
        public static string MutexName(string lockDirectory, string key)
        {
            string user = "";
            try { user = (Environment.UserDomainName ?? "") + "\\" + (Environment.UserName ?? ""); } catch { }
            string material = user + "|" + (lockDirectory ?? "").Trim().TrimEnd('\\', '/').ToLowerInvariant() + "|" + key;
            byte[] hash;
            using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
            StringBuilder sb = new StringBuilder("Local\\codeLess.lock.");
            for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        private static CrossProcessLock TryAcquireMutex(string name, int timeout)
        {
            Mutex m = new Mutex(false, name);
            bool owned = false;
            try
            {
                try { owned = m.WaitOne(timeout); }
                catch (AbandonedMutexException) { owned = true; } // previous holder died: we own it now
                if (!owned) { m.Dispose(); return null; }
                CrossProcessLock l = new CrossProcessLock();
                l.mutex = m;
                return l;
            }
            catch
            {
                if (owned) { try { m.ReleaseMutex(); } catch { } }
                m.Dispose();
                throw;
            }
        }

        private static CrossProcessLock TryAcquireFile(string lockDirectory, string key, int timeout)
        {
            string dir = string.IsNullOrEmpty(lockDirectory) ? Path.GetTempPath() : lockDirectory;
            try { FileSecretBackend.EnsureOwnerOnlyDirectory(dir, null); }
            catch (SecureStoreException) { /* still usable as a lock even if the mode could not be tightened */ }
            string path = Path.Combine(dir, key + ".lock");
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeout);
            while (true)
            {
                try
                {
                    FileStream fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    CrossProcessLock l = new CrossProcessLock();
                    l.lockFile = fs;
                    return l;
                }
                catch (IOException)
                {
                    // held by another process (or another thread of this one)
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
                if (DateTime.UtcNow >= deadline) return null;
                Thread.Sleep(RetrySleepMs);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 1) return;
            if (mutex != null)
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
                mutex = null;
            }
            if (lockFile != null)
            {
                // The file itself stays (deleting it would race with a waiter that already opened it).
                try { lockFile.Dispose(); } catch { }
                lockFile = null;
            }
        }
    }
}
