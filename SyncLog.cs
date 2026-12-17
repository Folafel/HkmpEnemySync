using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace HkmpEnemySync
{
    /// <summary>
    /// Dedicated, thread-safe logger for the EnemySync mod.
    /// Writes every line to EnemySync.log (next to the mod DLL, falling back to the game's
    /// persistent data folder) and mirrors Info/Warn/Error lines to the Modding API ModLog.
    /// Unity and Modding API access is done through reflection so the same assembly can also
    /// run inside HKMP's standalone server, where those assemblies are not present.
    /// </summary>
    internal static class SyncLog
    {
        private const long MaxLogBytes = 4 * 1024 * 1024;
        private const string ModLogTag = "[EnemySync] ";

        private static readonly object Locker = new object();
        private static StreamWriter _writer;
        private static string _logPath = "";
        private static bool _initialized;

        private static bool _modLogResolved;
        private static MethodInfo _modLogInfo;
        private static MethodInfo _modLogWarn;
        private static MethodInfo _modLogError;

        public static string LogPath
        {
            get
            {
                if (!_initialized)
                {
                    Initialize();
                }

                return _logPath;
            }
        }

        public static void Initialize()
        {
            lock (Locker)
            {
                if (_initialized)
                {
                    return;
                }

                _initialized = true;

                var candidates = new List<string>();
                try
                {
                    var assemblyDir = Path.GetDirectoryName(typeof(SyncLog).Assembly.Location);
                    if (!string.IsNullOrEmpty(assemblyDir))
                    {
                        candidates.Add(Path.Combine(assemblyDir, "EnemySync.log"));
                    }
                }
                catch (Exception)
                {
                    // Ignore and try the other candidate locations.
                }

                try
                {
                    var persistent = GetPersistentDataPath();
                    if (!string.IsNullOrEmpty(persistent))
                    {
                        candidates.Add(Path.Combine(persistent, "EnemySync.log"));
                    }
                }
                catch (Exception)
                {
                    // Ignore.
                }

                try
                {
                    var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    if (!string.IsNullOrEmpty(baseDir))
                    {
                        candidates.Add(Path.Combine(baseDir, "EnemySync.log"));
                    }
                }
                catch (Exception)
                {
                    // Ignore.
                }

                foreach (var candidate in candidates)
                {
                    try
                    {
                        var directory = Path.GetDirectoryName(candidate);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        if (File.Exists(candidate))
                        {
                            var info = new FileInfo(candidate);
                            if (info.Length > MaxLogBytes)
                            {
                                var previous = candidate + ".prev";
                                if (File.Exists(previous))
                                {
                                    File.Delete(previous);
                                }

                                File.Move(candidate, previous);
                            }
                        }

                        var stream = new FileStream(
                            candidate,
                            FileMode.Append,
                            FileAccess.Write,
                            FileShare.ReadWrite
                        );
                        _writer = new StreamWriter(stream, new UTF8Encoding(false))
                        {
                            AutoFlush = true
                        };
                        _logPath = candidate;
                        break;
                    }
                    catch (Exception)
                    {
                        _writer = null;
                    }
                }

                WriteRaw("INFO", "================================================================");
                WriteRaw(
                    "INFO",
                    $"EnemySync standalone mod v{Identifier.Version} (addon v{Identifier.AddonVersion}, protocol v{Protocol.Version}) starting; log file: {(_logPath.Length > 0 ? _logPath : "<unavailable>")}"
                );
            }
        }

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Warn(string message)
        {
            Write("WARN", message);
        }

        public static void Error(string message)
        {
            Write("ERROR", message);
        }

        public static void Debug(string message)
        {
            Write("DEBUG", message);
        }

        public static void Exception(string context, Exception exception)
        {
            Write("ERROR", context + ": " + exception);
        }

        private static string GetPersistentDataPath()
        {
            try
            {
                var coreModule = Type.GetType(
                    "UnityEngine.Application, UnityEngine.CoreModule",
                    false
                );
                var property = coreModule?.GetProperty(
                    "persistentDataPath",
                    BindingFlags.Public | BindingFlags.Static
                );
                return property?.GetValue(null, null) as string;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void ResolveModLog()
        {
            if (_modLogResolved)
            {
                return;
            }

            _modLogResolved = true;
            try
            {
                var loggerType = Type.GetType("Modding.Logger, Assembly-CSharp", false);
                if (loggerType == null)
                {
                    return;
                }

                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                _modLogInfo = loggerType.GetMethod("Log", flags, null, new[] { typeof(string) }, null);
                _modLogWarn = loggerType.GetMethod("LogWarn", flags, null, new[] { typeof(string) }, null);
                _modLogError = loggerType.GetMethod("LogError", flags, null, new[] { typeof(string) }, null);
            }
            catch (Exception)
            {
                _modLogInfo = null;
                _modLogWarn = null;
                _modLogError = null;
            }
        }

        private static void Write(string level, string message)
        {
            if (!_initialized)
            {
                Initialize();
            }

            WriteRaw(level, message);

            // Mirror to ModLog.txt so key events are visible there too.
            if (level == "DEBUG")
            {
                return;
            }

            try
            {
                ResolveModLog();
                var target = level == "ERROR" ? _modLogError : level == "WARN" ? _modLogWarn : _modLogInfo;
                target?.Invoke(null, new object[] { ModLogTag + message });
            }
            catch (Exception)
            {
                // Logging must never break gameplay.
            }
        }

        private static void WriteRaw(string level, string message)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
            lock (Locker)
            {
                if (_writer == null)
                {
                    return;
                }

                try
                {
                    _writer.WriteLine(line);
                }
                catch (Exception)
                {
                    // Ignore IO errors.
                }
            }
        }
    }
}
