using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FurutaPendulum.Cli
{
    /// <summary>
    /// 异步 UTF-8 诊断日志。控制层周期回调禁止调用：入队也有锁/分配，会把 500µs 拍拉长。
    /// 队列满则丢行计数，不阻塞写者。单文件约 20MB 翻页，超 30 天或超 100 个文件才清。
    /// 落点 %LocalAppData%\DarraEtherCAT\FurutaPendulum\logs\，可用 --log 显式改写。
    /// </summary>
    internal sealed class DiagnosticLogWriter : IDisposable
    {
        private const long MAX_FILE_BYTES = 20L * 1024 * 1024;
        private const string FILE_PREFIX = "furuta_pendulum_";

        private readonly BlockingCollection<string> _queue = new BlockingCollection<string>(8192);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _worker;
        private readonly object _fileGate = new object();
        private StreamWriter _writer;
        private string _date;
        private int _part;
        private long _droppedCount;
        private int _isHealthy = 1;
        private string _lastError;

        /// <summary>当前日志目录（--log 指到具体文件时为其所在目录）。</summary>
        public string DirectoryPath { get; }

        /// <summary>当前正在写的日志文件绝对路径；尚未开写时为 null。</summary>
        public string CurrentFilePath { get; private set; }

        /// <summary>--log 显式指定的落点；为 null 时按日期翻页。</summary>
        public string FixedFilePath { get; }

        public long DroppedCount { get { return Interlocked.Read(ref _droppedCount); } }
        public bool IsHealthy { get { return Volatile.Read(ref _isHealthy) != 0; } }
        public string LastError { get { return Volatile.Read(ref _lastError); } }

        public DiagnosticLogWriter()
            : this(null)
        {
        }

        /// <summary>fixedFilePath 非空时日志固定写该文件（不翻页、不按前缀清理）。</summary>
        public DiagnosticLogWriter(string fixedFilePath)
        {
            if (!string.IsNullOrWhiteSpace(fixedFilePath))
            {
                FixedFilePath = Path.GetFullPath(fixedFilePath);
                DirectoryPath = Path.GetDirectoryName(FixedFilePath) ?? string.Empty;
            }
            else
            {
                DirectoryPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DarraEtherCAT", "FurutaPendulum", "logs");
            }
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                if (FixedFilePath == null) Cleanup();
                // 构造期就把文件建好：log-path 要能立刻报出真实路径，不必等第一条日志。
                EnsureWriter();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PublishError(ex);
            }
            _worker = Task.Run((Action)Work);
        }

        /// <summary>入队一行。队列满丢行计数、不阻塞。调用方必须在非控制周期线程。</summary>
        public void Write(string line)
        {
            if (!_queue.TryAdd(line)) Interlocked.Increment(ref _droppedCount);
        }

        private void Work()
        {
            try
            {
                foreach (string line in _queue.GetConsumingEnumerable(_cts.Token))
                {
                    bool written = false;
                    for (int retry = 0; retry < 3 && !written; retry++)
                    {
                        try
                        {
                            EnsureWriter();
                            _writer.WriteLine(line);
                            _writer.Flush();
                            Volatile.Write(ref _isHealthy, 1);
                            written = true;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            PublishError(ex);
                            lock (_fileGate)
                            {
                                if (_writer != null)
                                {
                                    try { _writer.Dispose(); }
                                    catch (IOException) { }
                                    _writer = null;
                                    CurrentFilePath = null;
                                }
                            }
                            if (retry < 2) Thread.Sleep(100);
                        }
                    }
                    if (!written) Interlocked.Increment(ref _droppedCount);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_fileGate)
                {
                    if (_writer != null) _writer.Dispose();
                    _writer = null;
                }
            }
        }

        private void EnsureWriter()
        {
            lock (_fileGate)
            {
                if (FixedFilePath != null)
                {
                    if (_writer != null) return;
                    Directory.CreateDirectory(DirectoryPath);
                    _writer = Open(FixedFilePath);
                    CurrentFilePath = FixedFilePath;
                    return;
                }

                Directory.CreateDirectory(DirectoryPath);
                string date = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (_writer != null && _date == date && _writer.BaseStream.Length < MAX_FILE_BYTES) return;
                if (_writer != null) _writer.Dispose();
                if (_date != date) { _date = date; _part = 0; }
                string path;
                do { path = Path.Combine(DirectoryPath, FILE_PREFIX + date + "_" + _part++.ToString("D3") + ".log"); }
                while (File.Exists(path) && new FileInfo(path).Length >= MAX_FILE_BYTES);
                _writer = Open(path);
                CurrentFilePath = path;
            }
        }

        private static StreamWriter Open(string path)
        {
            var writer = new StreamWriter(
                new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(true));
            writer.AutoFlush = true;
            return writer;
        }

        private void PublishError(Exception ex)
        {
            Volatile.Write(ref _isHealthy, 0);
            Volatile.Write(ref _lastError, ex.GetType().Name + ": " + ex.Message);
        }

        private void Cleanup()
        {
            FileInfo[] files = new DirectoryInfo(DirectoryPath).GetFiles(FILE_PREFIX + "*.log");
            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            DateTime cutoff = DateTime.UtcNow.AddDays(-30);
            for (int i = 0; i < files.Length; i++)
                if (i >= 100 || files[i].LastWriteTimeUtc < cutoff)
                    try { files[i].Delete(); } catch (IOException) { }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            if (!_worker.Wait(3000)) _cts.Cancel();
            _queue.Dispose();
            _cts.Dispose();
        }
    }
}
