using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace BlackShark
{
    /// <summary>本地 HTTP API：让 AI / 脚本直接读取状态、下发命令，不必走 UIA。
    /// 只监听 127.0.0.1，不对外暴露。</summary>
    public class ApiServer
    {
        readonly MainWindow _form;
        readonly int _port;
        HttpListener _listener;
        Thread _thread;
        volatile bool _running;

        public int Port { get { return _port; } }
        public bool IsRunning { get { return _running; } }
        public string LastError { get; private set; }

        public ApiServer(MainWindow form, int port)
        {
            _form = form;
            _port = port;
        }

        public bool Start()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://127.0.0.1:" + _port + "/");
                _listener.Start();
                _running = true;
                _thread = new Thread(Loop);
                _thread.IsBackground = true;
                _thread.Name = "ApiServer";
                _thread.Start();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _running = false;
                return false;
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_listener != null) _listener.Close(); } catch { }
            _listener = null;
        }

        void Loop()
        {
            while (_running)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                    continue;
                }
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    Handle((HttpListenerContext)state);
                }, ctx);
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url.AbsolutePath;
                if (path.Length > 1 && path.EndsWith("/")) path = path.Substring(0, path.Length - 1);
                string query = ctx.Request.Url.Query;
                string method = ctx.Request.HttpMethod;

                string body;
                if (path == "" || path == "/" || path == "/state")
                {
                    body = _form.ApiGetState();
                }
                else if (path == "/help")
                {
                    body = ApiHelp();
                }
                else if (method == "GET" || method == "POST")
                {
                    body = _form.ApiHandle(path, query);
                }
                else
                {
                    body = "{\"error\":\"unsupported method\"}";
                }
                WriteJson(ctx, body);
            }
            catch (Exception ex)
            {
                try { WriteJson(ctx, "{\"ok\":false,\"error\":\"" + Escape(ex.Message) + "\"}"); }
                catch { }
            }
        }

        static string Escape(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        static void WriteJson(HttpListenerContext ctx, string body)
        {
            byte[] data = Encoding.UTF8.GetBytes(body ?? "{}");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.OutputStream.Close();
        }

        string ApiHelp()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"服务\":\"黑鲨 BRB02 控制台本地 API\",\"端口\":" + _port + ",\"端点\":[");
            sb.Append("{\"GET /state\":\"读取完整状态（连接/温度/转速/模式/曲线/开关）\"},");
            sb.Append("{\"POST /rpm?value=3000\":\"切手动模式并设目标转速 1410-4500\"},");
            sb.Append("{\"POST /auto?on=1\":\"切换智能变频(1)或固定转速(0)\"},");
            sb.Append("{\"POST /curve?temps=20,45,65,85&rpms=1560,1800,2700,4200\":\"设置曲线（2-8 点，温度递增、转速单调不减）\"},");
            sb.Append("{\"POST /source?value=0\":\"温控参照 0=CPU 1=GPU 2=取高\"},");
            sb.Append("{\"POST /switch?smart=1&poweron=0\":\"设备固件开关：智能启停 / 通电自启\"},");
            sb.Append("{\"POST /tuning?deadband=80&interval=1800&smooth=5\":\"调速参数\"},");
            sb.Append("{\"POST /screen/black\":\"把设备屏幕恢复为纯黑（测试后清理）\"},");
            sb.Append("{\"POST /rgb?slot=1&speed=2750&bright=80&r=0&g=255&b=73\":\"写灯效槽位 1-8\"},");
            sb.Append("{\"POST /show\":\"把主窗口带到前台\"},");
            sb.Append("{\"POST /quit\":\"退出程序\"}");
            sb.Append("]}");
            return sb.ToString();
        }
    }
}

