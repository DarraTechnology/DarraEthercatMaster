using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 异步 UTF-8 诊断日志。周期回调只入队，不阻塞控制线程。
    /// 落点 %LocalAppData%\DarraEtherCAT\RobotToolChanger\logs\，可用 --log 显式改写。
    /// </summary>
    internal sealed class DiagnosticLog : IDisposable
    {
        private const long MaxFileBytes = 20L * 1024 * 1024;
        private const string FilePrefix = "robot_tool_changer_";

        private readonly BlockingCollection<string> _queue = new BlockingCollection<string>(8192);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Task _worker;
        private readonly object _fileGate = new object();
        private readonly string _fixedPath;
        private StreamWriter _writer;
        private string _date;
        private int _part;
        private long _dropped;
        private string _lastError;

        public string DirectoryPath { get; private set; }
        public string CurrentFilePath { get; private set; }
        public long DroppedCount { get { return Interlocked.Read(ref _dropped); } }
        public string LastError { get { return Volatile.Read(ref _lastError); } }

        public DiagnosticLog(string fixedFilePath)
        {
            if (!string.IsNullOrWhiteSpace(fixedFilePath))
            {
                _fixedPath = Path.GetFullPath(fixedFilePath);
                DirectoryPath = Path.GetDirectoryName(_fixedPath) ?? string.Empty;
            }
            else
            {
                DirectoryPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DarraEtherCAT", "RobotToolChanger", "logs");
            }
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                EnsureWriter();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PublishError(ex);
            }
            _worker = Task.Run((Action)Work);
        }

        public void Write(string line)
        {
            if (line == null) return;
            if (!_queue.TryAdd(line)) Interlocked.Increment(ref _dropped);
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
                            written = true;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            PublishError(ex);
                            lock (_fileGate)
                            {
                                if (_writer != null)
                                {
                                    try { _writer.Dispose(); } catch (IOException) { }
                                    _writer = null;
                                    CurrentFilePath = null;
                                }
                            }
                            if (retry < 2) Thread.Sleep(100);
                        }
                    }
                    if (!written) Interlocked.Increment(ref _dropped);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        private void EnsureWriter()
        {
            lock (_fileGate)
            {
                string target = _fixedPath;
                if (target == null)
                {
                    string today = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    if (_writer != null && _date == today && _writer.BaseStream.Length < MaxFileBytes) return;
                    if (_writer != null)
                    {
                        try { _writer.Dispose(); } catch (IOException) { }
                        _writer = null;
                    }
                    _date = today;
                    string path;
                    do
                    {
                        path = Path.Combine(DirectoryPath, string.Format(CultureInfo.InvariantCulture,
                            "{0}{1}_{2:00}.log", FilePrefix, today, _part++));
                    }
                    while (File.Exists(path) && new FileInfo(path).Length >= 2L * 1024 * 1024);
                    target = path;
                }
                else if (_writer != null)
                {
                    return;
                }

                _writer = new StreamWriter(new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(false));
                _writer.AutoFlush = true;
                CurrentFilePath = target;
            }
        }

        private void PublishError(Exception ex)
        {
            Volatile.Write(ref _lastError, ex.GetType().Name + ": " + ex.Message);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (Exception) { }
            try { _queue.CompleteAdding(); } catch (Exception) { }
            try { _worker.Wait(1500); } catch (Exception) { }
            lock (_fileGate)
            {
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch (IOException) { }
                    _writer = null;
                }
            }
        }
    }
}
