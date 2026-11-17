using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 异步 UTF-8 诊断日志。PDO 周期回调禁止调用：入队也有锁/分配，会把 1ms 拍拉长。
    /// 队列满则丢行计数，不阻塞写者。单文件约 20MB 翻页，超 30 天或超 100 个文件才清。
    /// </summary>
    internal sealed class DiagnosticLogWriter : IDisposable
    {
        private const long MAX_FILE_BYTES = 20L * 1024 * 1024;
        private readonly BlockingCollection<string> _queue = new BlockingCollection<string>(8192);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _worker;
        private StreamWriter _writer;
        private string _date;
        private int _part;
        private long _droppedCount;
        private int _isHealthy = 1;
        private string _lastError;

        public string DirectoryPath { get; }
        public long DroppedCount { get { return Interlocked.Read(ref _droppedCount); } }
        public bool IsHealthy { get { return Volatile.Read(ref _isHealthy) != 0; } }
        public string LastError { get { return Volatile.Read(ref _lastError); } }

        public DiagnosticLogWriter()
        {
            DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DarraEtherCAT", "HCFA_X3E_QuarterTurn", "logs");
            try { Directory.CreateDirectory(DirectoryPath); Cleanup(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { PublishError(ex); }
            _worker = Task.Run((Action)Work);
        }

        public void Write(string line)
        {
            // 满则丢。调用方必须在非 PDO 线程；这里不做分配以外的阻塞。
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
                            if (_writer != null) { try { _writer.Dispose(); } catch (IOException) { } _writer = null; }
                            if (retry < 2) Thread.Sleep(100);
                        }
                    }
                    if (!written) Interlocked.Increment(ref _droppedCount);
                }
            }
            catch (OperationCanceledException) { }
            finally { if (_writer != null) _writer.Dispose(); }
        }

        private void EnsureWriter()
        {
            Directory.CreateDirectory(DirectoryPath);
            string date = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            if (_writer != null && _date == date && _writer.BaseStream.Length < MAX_FILE_BYTES) return;
            if (_writer != null) _writer.Dispose();
            if (_date != date) { _date = date; _part = 0; }
            string path;
            do { path = Path.Combine(DirectoryPath, "hcfa_x3e_" + date + "_" + _part++.ToString("D3") + ".log"); }
            while (File.Exists(path) && new FileInfo(path).Length >= MAX_FILE_BYTES);
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
            _writer.AutoFlush = true;
        }

        private void PublishError(Exception ex)
        {
            Volatile.Write(ref _isHealthy, 0);
            Volatile.Write(ref _lastError, ex.GetType().Name + ": " + ex.Message);
        }

        private void Cleanup()
        {
            FileInfo[] files = new DirectoryInfo(DirectoryPath).GetFiles("hcfa_x3e_*.log");
            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            DateTime cutoff = DateTime.UtcNow.AddDays(-30);
            for (int i = 0; i < files.Length; i++)
                if (i >= 100 || files[i].LastWriteTimeUtc < cutoff) try { files[i].Delete(); } catch (IOException) { }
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
