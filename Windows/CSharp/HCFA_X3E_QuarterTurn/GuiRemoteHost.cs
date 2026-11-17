using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// GUI 按钮遥控：只绑 127.0.0.1，一行一个命令，映射到同一套按钮处理。
    /// 命令：PING STATUS CONNECT DISCONNECT RESET ENABLE DISABLE START STOP
    /// </summary>
    internal sealed class GuiRemoteHost : IDisposable
    {
        public const int Port = 18791;

        private readonly Func<string, string> _handler;
        private readonly TcpListener _listener;
        private readonly Thread _thread;
        private volatile int _stop;

        public GuiRemoteHost(Func<string, string> handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _thread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "HCFA-GUI-Remote",
                Priority = ThreadPriority.BelowNormal
            };
            _thread.Start();
        }

        // 只服务本机；一连接一行命令即关。Pending 轮询避免 Accept 堵在 Dispose。
        private void AcceptLoop()
        {
            while (Volatile.Read(ref _stop) == 0)
            {
                TcpClient client = null;
                try
                {
                    if (!_listener.Pending())
                    {
                        Thread.Sleep(50);
                        continue;
                    }
                    client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    Serve(client);
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref _stop) != 0)
                        return;
                    System.Diagnostics.Debug.WriteLine(
                        "[HCFA-GUI-Remote] AcceptLoop " + ex.GetType().Name + " " + (ex.Message ?? ""));
                }
                finally
                {
                    try { client?.Close(); }
                    catch (Exception) { }
                }
            }
        }

        private void Serve(TcpClient client)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII, false, 256, true))
            using (var writer = new StreamWriter(stream, Encoding.ASCII, 256, true) { NewLine = "\n", AutoFlush = true })
            {
                // 一行一个命令，映射到同一套按钮处理。回复也必须单行。
                stream.ReadTimeout = 8000;
                stream.WriteTimeout = 8000;
                string line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                {
                    writer.WriteLine("FAIL empty");
                    return;
                }
                string reply;
                try
                {
                    reply = _handler(line.Trim()) ?? "FAIL no-result";
                }
                catch (Exception ex)
                {
                    reply = "FAIL " + ex.GetType().Name + " " + (ex.Message ?? "").Replace('\r', ' ').Replace('\n', ' ');
                }
                if (reply.IndexOf('\n') >= 0)
                    reply = reply.Replace("\r", " ").Replace("\n", " ");
                writer.WriteLine(reply);
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref _stop, 1);
            try { _listener.Stop(); }
            catch (Exception) { }
            try
            {
                if (!_thread.Join(1000))
                    _thread.Interrupt();
            }
            catch (Exception) { }
        }
    }
}
