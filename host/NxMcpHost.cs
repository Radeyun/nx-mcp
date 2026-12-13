// NX MCP host: an NX Open .NET add-in that serves MCP sidecar requests inside interactive NX.
//
// * A background thread owns a loopback TCP listener (random port, 256-bit token, one JSON
//   line per request/response). Requests run one at a time.
// * Each request is marshalled onto NX's UI thread through a hidden WinForms control and only
//   starts after UF_UI_lock_ug_access succeeds, so it never collides with an open dialog.
// * Mutating operations get a visible undo mark; a failed operation is rolled back to it.
// * Operations live in ops/*.cs and are compiled at start and on "reload" (CodeDom, C# 5),
//   so they can be fixed without restarting NX. "exec" compiles and runs a C# snippet the
//   same way.
//
// Build: host/build.ps1 (in-box .NET Framework csc.exe; C# 5 syntax only).

using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.CSharp;
using NXOpen;
using NXOpen.UF;

/// <summary>NX entry points: Startup (startup folder), Main (File > Execute > NX Open).</summary>
public static class NxMcpHostEntry
{
    public static int Startup()
    {
        NxMcp.Host.Start(false);
        return 0;
    }

    public static void Main(string[] args)
    {
        NxMcp.Host.Toggle();
    }

    public static int GetUnloadOption(string arg)
    {
        return (int)Session.LibraryUnloadOption.AtTermination;
    }
}

namespace NxMcp
{
    /// <summary>Marks a public static method of an ops class as an operation.
    /// Signature: object name(Ctx ctx, Dictionary&lt;string, object&gt; p).</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class OpAttribute : Attribute
    {
        /// <summary>Wrap the call in a visible undo mark and roll back on failure.</summary>
        public bool Undo = true;
        public string Doc = "";
    }

    /// <summary>An error with a stable code for the agent.</summary>
    public sealed class OpError : Exception
    {
        public readonly string Code;
        public readonly string Hint;
        public readonly object Details;

        public OpError(string code, string message) : this(code, message, null, null) { }

        public OpError(string code, string message, string hint) : this(code, message, hint, null) { }

        public OpError(string code, string message, string hint, object details) : base(message)
        {
            Code = code;
            Hint = hint;
            Details = details;
        }
    }

    /// <summary>What an operation gets: the NX session plus host services.</summary>
    public sealed class Ctx
    {
        public Session Session;
        public UFSession UF;
        public Session.UndoMarkId Mark;
        public bool HasMark;
        public string DefaultDir;
        public string StateDir;
        /// <summary>Survives between calls (for exec snippets). Cleared on reload.</summary>
        public Dictionary<string, object> Vars;
        public List<string> Warnings = new List<string>();
        /// <summary>Set by ops after which NX has dropped its undo history (save, open, new, close).</summary>
        public bool ResetUndo;

        public Part Work { get { return Session.Parts.Work; } }
        public Part Display { get { return Session.Parts.Display; } }

        public void Warn(string message) { Warnings.Add(message); }
        public void Log(string message) { Host.Log(message); }
    }

    /// <summary>Parameter access for ops. Numbers arrive as int/long/decimal/double.</summary>
    public static class P
    {
        public static bool Has(Dictionary<string, object> p, string key)
        {
            return p != null && p.ContainsKey(key) && p[key] != null;
        }

        public static object Get(Dictionary<string, object> p, string key)
        {
            return Has(p, key) ? p[key] : null;
        }

        public static string Str(Dictionary<string, object> p, string key, string def = null)
        {
            if (!Has(p, key)) return def;
            object v = p[key];
            if (v is string) return (string)v;
            if (IsNumber(v)) return Fmt(ToDouble(v));
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static string ReqStr(Dictionary<string, object> p, string key)
        {
            string s = Str(p, key);
            if (string.IsNullOrEmpty(s)) throw new OpError("BAD_PARAMS", "Missing parameter '" + key + "'.");
            return s;
        }

        public static double Num(Dictionary<string, object> p, string key, double def)
        {
            if (!Has(p, key)) return def;
            return ToDouble(p[key], key);
        }

        public static double ReqNum(Dictionary<string, object> p, string key)
        {
            if (!Has(p, key)) throw new OpError("BAD_PARAMS", "Missing parameter '" + key + "'.");
            return ToDouble(p[key], key);
        }

        public static int Int(Dictionary<string, object> p, string key, int def)
        {
            return Has(p, key) ? (int)Math.Round(ToDouble(p[key], key)) : def;
        }

        public static bool Bool(Dictionary<string, object> p, string key, bool def)
        {
            if (!Has(p, key)) return def;
            object v = p[key];
            if (v is bool) return (bool)v;
            if (v is string) return ((string)v).Trim().ToLowerInvariant() == "true";
            return ToDouble(v, key) != 0;
        }

        /// <summary>A dimension that may be a number or an NX expression ("L", "T/2").</summary>
        public static string Expr(Dictionary<string, object> p, string key, string def)
        {
            if (!Has(p, key)) return def;
            object v = p[key];
            if (v is string) return ((string)v).Trim();
            return Fmt(ToDouble(v, key));
        }

        public static string ReqExpr(Dictionary<string, object> p, string key)
        {
            string e = Expr(p, key, null);
            if (string.IsNullOrEmpty(e)) throw new OpError("BAD_PARAMS", "Missing parameter '" + key + "'.");
            return e;
        }

        public static IList List(Dictionary<string, object> p, string key)
        {
            if (!Has(p, key)) return null;
            return AsList(p[key]);
        }

        public static IList AsList(object v)
        {
            if (v == null) return null;
            if (v is string) return new object[] { v };
            IList l = v as IList;
            if (l != null) return l;
            return new object[] { v };
        }

        public static Dictionary<string, object> Dict(Dictionary<string, object> p, string key)
        {
            return Has(p, key) ? p[key] as Dictionary<string, object> : null;
        }

        public static double[] Vec(object v, int n, string what)
        {
            IList l = v as IList;
            if (l == null || l.Count != n)
                throw new OpError("BAD_PARAMS", what + " must be a list of " + n + " numbers.");
            var r = new double[n];
            for (int i = 0; i < n; i++) r[i] = ToDouble(l[i], what);
            return r;
        }

        public static bool IsNumber(object v)
        {
            return v is int || v is long || v is double || v is decimal || v is float || v is short;
        }

        public static double ToDouble(object v, string what = "value")
        {
            if (v == null) throw new OpError("BAD_PARAMS", what + " is null.");
            if (v is string)
            {
                double d;
                if (double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
                throw new OpError("BAD_PARAMS", what + " must be a number, got '" + v + "'.");
            }
            try
            {
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                throw new OpError("BAD_PARAMS", what + " must be a number.");
            }
        }

        public static string Fmt(double d)
        {
            return d.ToString("0.##########", CultureInfo.InvariantCulture);
        }
    }

    public static class Host
    {
        public const string Version = "1.0.0";
        public const string ReadyStatus = "NX MCP ready";

        private static readonly object LogLock = new object();
        private static string stateDir;
        private static string opsDir;
        private static string defaultDir;
        private static string token;
        private static Control marshal;
        private static TcpListener listener;
        private static Thread serverThread;
        private static volatile bool stopping;
        private static bool executing;
        private static Assembly opsAssembly;
        private static int buildCounter;
        private static readonly Dictionary<string, MethodInfo> ops = new Dictionary<string, MethodInfo>();
        private static readonly Dictionary<string, OpAttribute> opInfo = new Dictionary<string, OpAttribute>();
        private static readonly List<Session.UndoMarkId> undoMarks = new List<Session.UndoMarkId>();
        private static Dictionary<string, object> vars = new Dictionary<string, object>();
        private static string lastBuildError;
        private static DateTime startedAt;

        public static bool Running { get { return listener != null; } }

        // ------------------------------------------------------------------ lifecycle

        public static void Toggle()
        {
            if (Running)
            {
                Stop("run again from NX");
                Show(NXMessageBox.DialogType.Information, "NX MCP stopped.");
                return;
            }
            Start(true);
        }

        public static void Start(bool interactive)
        {
            if (Running) return;
            try
            {
                LoadConfig();
                Directory.CreateDirectory(stateDir);
                Log("---- starting NX MCP host " + Version + " (pid " + Process.GetCurrentProcess().Id + ")");
                AppDomain.CurrentDomain.AssemblyResolve -= Resolve;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;

                marshal = new Control();
                IntPtr handle = marshal.Handle;  // bind the marshalling window to this (UI) thread

                string buildError = BuildOps();

                var bytes = new byte[32];
                using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
                token = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

                stopping = false;
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                serverThread = new Thread(Serve);
                serverThread.IsBackground = true;
                serverThread.Name = "NX MCP listener";
                serverThread.Start();

                WriteDescriptor(port);
                startedAt = DateTime.Now;
                SetStatus(ReadyStatus);
                Log("listening on 127.0.0.1:" + port + ", ops " + ops.Count + (buildError != null ? " (ops build FAILED)" : ""));
                if (interactive)
                {
                    Show(NXMessageBox.DialogType.Information,
                        "NX MCP is running on 127.0.0.1:" + port + " with " + ops.Count + " operations." +
                        (buildError != null ? "\n\nOps did not compile:\n" + Truncate(buildError, 1500) : "") +
                        "\n\nRun this file again to stop it.");
                }
            }
            catch (Exception e)
            {
                Log("start failed: " + e);
                SetStatus("NX MCP did not start: " + e.Message);
                if (interactive) Show(NXMessageBox.DialogType.Error, "NX MCP did not start:\n" + e.Message);
                try { Stop("start failed"); } catch (Exception) { }
            }
        }

        public static void Stop(string reason)
        {
            stopping = true;
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            listener = null;
            try
            {
                string d = DescriptorPath;
                if (File.Exists(d) && File.ReadAllText(d).Contains("\"" + token + "\"")) File.Delete(d);
            }
            catch (Exception) { }
            Log("stopped: " + reason);
            SetStatus("NX MCP stopped");
        }

        private static string DescriptorPath { get { return Path.Combine(stateDir, "bridge.json"); } }

        private static void LoadConfig()
        {
            string dllDir = Path.GetDirectoryName(typeof(Host).Assembly.Location);
            Dictionary<string, object> cfg = null;
            foreach (string candidate in new[] { Path.Combine(dllDir, "nxmcp.json") })
            {
                if (File.Exists(candidate))
                {
                    cfg = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(candidate)) as Dictionary<string, object>;
                    break;
                }
            }
            if (cfg == null) cfg = new Dictionary<string, object>();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // Repo layout: <repo>\nx_user\startup\NxMcpHost.dll and <repo>\ops, so the default
            // works wherever the repo is cloned.
            string repoOps = Path.GetFullPath(Path.Combine(dllDir, "..", "..", "ops"));
            string defOps = Directory.Exists(repoOps) ? repoOps : Path.Combine(dllDir, "ops");
            stateDir = Setting(cfg, "NXMCP_STATE_DIR", "state_dir", Path.Combine(home, ".nxmcp"), dllDir);
            opsDir = Setting(cfg, "NXMCP_OPS_DIR", "ops_dir", defOps, dllDir);
            defaultDir = Setting(cfg, "NXMCP_DEFAULT_DIR", "default_dir", Path.Combine(home, "Documents", "NX_MCP"), dllDir);
        }

        /// <summary>Environment variable, else nxmcp.json, else default. %VARS% are expanded and
        /// relative paths are taken from the DLL's folder.</summary>
        private static string Setting(Dictionary<string, object> cfg, string env, string key, string def, string baseDir)
        {
            string v = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrEmpty(v) && cfg.ContainsKey(key)) v = cfg[key] as string;
            if (string.IsNullOrEmpty(v)) v = def;
            v = Environment.ExpandEnvironmentVariables(v);
            return Path.GetFullPath(Path.IsPathRooted(v) ? v : Path.Combine(baseDir, v));
        }

        private static void WriteDescriptor(int port)
        {
            string nxVersion = "";
            try { nxVersion = Session.GetSession().GetEnvironmentVariableValue("UGII_VERSION"); } catch (Exception) { }
            var d = new Dictionary<string, object>();
            d["host"] = "127.0.0.1";
            d["port"] = port;
            d["token"] = token;
            d["pid"] = Process.GetCurrentProcess().Id;
            d["nx_version"] = nxVersion;
            d["host_version"] = Version;
            d["started"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture);
            string tmp = DescriptorPath + ".tmp";
            File.WriteAllText(tmp, Serializer().Serialize(d));
            if (File.Exists(DescriptorPath)) File.Delete(DescriptorPath);
            File.Move(tmp, DescriptorPath);
        }

        // ------------------------------------------------------------------ socket server

        private static void Serve()
        {
            while (!stopping)
            {
                TcpClient client = null;
                try
                {
                    TcpListener l = listener;
                    if (l == null) break;
                    client = l.AcceptTcpClient();
                }
                catch (Exception)
                {
                    if (stopping) break;
                    Thread.Sleep(100);
                    continue;
                }
                try
                {
                    Handle(client);
                }
                catch (Exception e)
                {
                    Log("connection error: " + e.Message);
                }
                finally
                {
                    try { client.Close(); } catch (Exception) { }
                }
            }
        }

        private static void Handle(TcpClient client)
        {
            client.ReceiveTimeout = 15000;
            client.SendTimeout = 15000;
            NetworkStream stream = client.GetStream();
            var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (true)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0) break;
                int nl = Array.IndexOf(chunk, (byte)'\n', 0, n);
                if (nl >= 0)
                {
                    buffer.Write(chunk, 0, nl);
                    break;
                }
                buffer.Write(chunk, 0, n);
                if (buffer.Length > 16 * 1024 * 1024) throw new IOException("request too large");
            }
            string text = Encoding.UTF8.GetString(buffer.ToArray());
            Dictionary<string, object> response;
            var clock = Stopwatch.StartNew();
            string method = "?";
            try
            {
                var request = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text) as Dictionary<string, object>;
                if (request == null) throw new OpError("BAD_REQUEST", "Request is not a JSON object.");
                if (!TokenOk(request.ContainsKey("token") ? request["token"] as string : null))
                    throw new OpError("UNAUTHORIZED", "Bad or missing token.");
                method = request.ContainsKey("method") ? request["method"] as string : null;
                if (string.IsNullOrEmpty(method)) throw new OpError("BAD_REQUEST", "Missing method.");
                var parameters = (request.ContainsKey("params") ? request["params"] : null) as Dictionary<string, object>
                                 ?? new Dictionary<string, object>();
                int timeout = request.ContainsKey("timeout") ? (int)P.ToDouble(request["timeout"]) : 600;
                object result = CallOnUiThread(method, parameters, timeout);
                response = new Dictionary<string, object>();
                response["ok"] = true;
                response["result"] = result;
            }
            catch (Exception e)
            {
                response = ErrorResponse(e, "not_started");
            }
            response["ms"] = clock.ElapsedMilliseconds;
            string json;
            try
            {
                json = Serializer().Serialize(response);
            }
            catch (Exception e)
            {
                json = Serializer().Serialize(ErrorResponse(new OpError("SERIALIZE_FAILED", "Result could not be serialized: " + e.Message), "committed"));
            }
            byte[] outBytes = Encoding.UTF8.GetBytes(json + "\n");
            stream.Write(outBytes, 0, outBytes.Length);
            stream.Flush();
            Log(method + " " + ((bool)(response.ContainsKey("ok") && (bool)response["ok"]) ? "ok" : ErrorCodeOf(response)) +
                " " + clock.ElapsedMilliseconds + " ms");
        }

        private static string ErrorCodeOf(Dictionary<string, object> response)
        {
            var e = response.ContainsKey("error") ? response["error"] as Dictionary<string, object> : null;
            return e != null && e.ContainsKey("code") ? e["code"] + "" : "error";
        }

        private static bool TokenOk(string given)
        {
            if (given == null || token == null || given.Length != token.Length) return false;
            int diff = 0;
            for (int i = 0; i < given.Length; i++) diff |= given[i] ^ token[i];
            return diff == 0;
        }

        public static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };
        }

        // ------------------------------------------------------------------ UI thread marshalling

        private sealed class Pending
        {
            public string Method;
            public Dictionary<string, object> Params;
            public int State;  // 0 queued, 1 running, 2 done, 3 cancelled
            public object Result;
            public Exception Error;
            public string BusyReason;
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public readonly AutoResetEvent Busy = new AutoResetEvent(false);
        }

        private static object CallOnUiThread(string method, Dictionary<string, object> parameters, int timeoutSeconds)
        {
            var pending = new Pending { Method = method, Params = parameters };
            var clock = Stopwatch.StartNew();
            TimeSpan queueTimeout = TimeSpan.FromSeconds(60);
            bool post = true;
            while (true)
            {
                if (stopping) throw new OpError("BRIDGE_STOPPING", "NX MCP is stopping.");
                if (post)
                {
                    post = false;
                    marshal.BeginInvoke(new MethodInvoker(delegate { Attempt(pending); }));
                }
                int signaled = WaitHandle.WaitAny(new WaitHandle[] { pending.Done, pending.Busy }, 500);
                int state;
                lock (pending)
                {
                    state = pending.State;
                    if (state == 0 && clock.Elapsed > queueTimeout)
                    {
                        pending.State = 3;
                        throw new OpError("NX_BUSY",
                            "NX did not accept the request within 60 s" + (pending.BusyReason != null ? ": " + pending.BusyReason : "."),
                            "Close the open dialog or finish the active command in NX, then retry.",
                            State("not_started"));
                    }
                }
                if (state == 2) break;
                if (state == 1)
                {
                    TimeSpan left = TimeSpan.FromSeconds(timeoutSeconds) - clock.Elapsed;
                    if (!pending.Done.WaitOne(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                    {
                        throw new OpError("TIMEOUT", "The NX operation is still running after " + timeoutSeconds + " s.",
                            "Do not replay it: inspect the model first (nx_model_info).", State("unknown"));
                    }
                    break;
                }
                if (signaled == 1)
                {
                    Thread.Sleep(250);
                    post = true;
                }
            }
            if (pending.Error != null) throw pending.Error;
            return pending.Result;
        }

        private static void Attempt(Pending pending)
        {
            lock (pending)
            {
                if (pending.State != 0) return;
            }
            if (executing)
            {
                lock (pending) pending.BusyReason = "another MCP call is running";
                pending.Busy.Set();
                return;
            }
            UFSession uf = UFSession.GetUFSession();
            int lockStatus;
            try { lockStatus = uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM); }
            catch (Exception) { lockStatus = -1; }
            if (lockStatus != UFConstants.UF_UI_LOCK_SET)
            {
                lock (pending) pending.BusyReason = "a dialog or command is active in NX";
                pending.Busy.Set();
                return;
            }
            lock (pending)
            {
                if (pending.State != 0)
                {
                    try { uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM); } catch (Exception) { }
                    return;
                }
                pending.State = 1;
            }
            executing = true;
            object result = null;
            Exception error = null;
            try
            {
                SetStatus("NX MCP: " + pending.Method);
                result = Execute(pending.Method, pending.Params);
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                executing = false;
                try { uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM); } catch (Exception) { }
                SetStatus(ReadyStatus);
            }
            lock (pending)
            {
                pending.Result = result;
                pending.Error = error;
                pending.State = 2;
            }
            pending.Done.Set();
        }

        // ------------------------------------------------------------------ dispatch (UI thread)

        private static object Execute(string method, Dictionary<string, object> p)
        {
            switch (method)
            {
                case "ping": return HostInfo();
                case "reload":
                {
                    string err = BuildOps();
                    if (err != null) throw new OpError("OPS_BUILD_FAILED", "Ops did not compile; the previous ops stay active.", null, err);
                    var r = HostInfo();
                    r["reloaded"] = true;
                    return r;
                }
                case "undo": return Undo(P.Int(p, "steps", 1));
                case "exec": return Exec(p);
                case "ops": return OpsList();
            }
            MethodInfo m;
            if (!ops.TryGetValue(method, out m))
            {
                throw new OpError("UNKNOWN_OP", "Unknown operation '" + method + "'." +
                    (lastBuildError != null ? " Ops failed to compile at last build." : ""), "Call 'ops' for the list.");
            }
            return RunOp(method, opInfo[method].Undo, delegate(Ctx ctx) { return m.Invoke(null, new object[] { ctx, p }); });
        }

        private static object RunOp(string method, bool withUndo, Func<Ctx, object> body)
        {
            Session session = Session.GetSession();
            var ctx = new Ctx
            {
                Session = session,
                UF = UFSession.GetUFSession(),
                DefaultDir = defaultDir,
                StateDir = stateDir,
                Vars = vars,
            };
            if (withUndo)
            {
                ctx.Mark = session.SetUndoMark(Session.MarkVisibility.Visible, "MCP " + method);
                ctx.HasMark = true;
            }
            object result;
            try
            {
                result = body(ctx);
            }
            catch (Exception raw)
            {
                Exception e = raw is TargetInvocationException && raw.InnerException != null ? raw.InnerException : raw;
                string state = "not_started";
                if (withUndo)
                {
                    try
                    {
                        session.UndoToMark(ctx.Mark, null);
                        session.DeleteUndoMark(ctx.Mark, null);
                        state = "rolled_back";
                    }
                    catch (Exception rollback)
                    {
                        state = "unknown";
                        Log("rollback failed after " + method + ": " + rollback.Message);
                    }
                }
                else
                {
                    state = "unknown";
                }
                throw new WrappedError(e, state);
            }
            if (withUndo)
            {
                undoMarks.Add(ctx.Mark);
                if (undoMarks.Count > 200) undoMarks.RemoveAt(0);
            }
            if (ctx.ResetUndo) undoMarks.Clear();
            if (ctx.Warnings.Count > 0)
            {
                var d = result as Dictionary<string, object>;
                if (d != null) d["warnings"] = ctx.Warnings;
            }
            return ToJsonable(result, 0);
        }

        private sealed class WrappedError : Exception
        {
            public readonly Exception Inner;
            public readonly string StateName;

            public WrappedError(Exception inner, string state) : base(inner.Message, inner)
            {
                Inner = inner;
                StateName = state;
            }
        }

        private static Dictionary<string, object> State(string s)
        {
            var d = new Dictionary<string, object>();
            d["execution_state"] = s;
            return d;
        }

        private static Dictionary<string, object> ErrorResponse(Exception e, string defaultState)
        {
            string state = defaultState;
            var w = e as WrappedError;
            if (w != null)
            {
                state = w.StateName;
                e = w.Inner;
            }
            var err = new Dictionary<string, object>();
            var op = e as OpError;
            var nx = e as NXException;
            if (op != null)
            {
                err["code"] = op.Code;
                err["message"] = op.Message;
                if (op.Hint != null) err["hint"] = op.Hint;
                if (op.Details != null)
                {
                    var dd = op.Details as Dictionary<string, object>;
                    if (dd != null && dd.ContainsKey("execution_state"))
                    {
                        state = dd["execution_state"] as string;
                    }
                    else
                    {
                        err["details"] = ToJsonable(op.Details, 0);
                    }
                }
            }
            else if (nx != null)
            {
                err["code"] = "NX_ERROR";
                err["message"] = nx.Message;
                err["nx_error_code"] = nx.ErrorCode;
                err["where"] = Where(nx);
            }
            else
            {
                err["code"] = "INTERNAL";
                err["message"] = e.GetType().Name + ": " + e.Message;
                err["where"] = Where(e);
            }
            err["execution_state"] = state;
            var r = new Dictionary<string, object>();
            r["ok"] = false;
            r["error"] = err;
            return r;
        }

        /// <summary>The innermost stack frames from ops/exec code (file:line), for quick fixes.</summary>
        private static string Where(Exception e)
        {
            string trace = e.StackTrace ?? "";
            var lines = trace.Split('\n')
                .Where(l => l.Contains(".cs:line") || l.Contains("NxMcpOps") || l.Contains("NxMcpExec"))
                .Select(l => l.Trim())
                .Take(4)
                .ToArray();
            return lines.Length > 0 ? string.Join(" <- ", lines) : Truncate(trace.Trim(), 600);
        }

        // ------------------------------------------------------------------ undo

        private static object Undo(int steps)
        {
            if (steps < 1) throw new OpError("BAD_PARAMS", "steps must be >= 1.");
            if (steps > undoMarks.Count)
                throw new OpError("NOTHING_TO_UNDO", "Only " + undoMarks.Count + " MCP step(s) can be undone in this session.",
                    "Steps made by hand in NX are not on this stack; use NX's own Undo for those.");
            Session session = Session.GetSession();
            Session.UndoMarkId target = undoMarks[undoMarks.Count - steps];
            try
            {
                session.UndoToMark(target, null);
            }
            catch (NXException e)
            {
                undoMarks.Clear();
                throw new OpError("NOTHING_TO_UNDO", "NX no longer has these undo steps (" + e.Message + ").",
                    "NX drops its undo history when a part is saved, opened or closed. Fix forward instead (nx_features, nx_expressions).");
            }
            try { session.DeleteUndoMark(target, null); } catch (Exception) { }
            undoMarks.RemoveRange(undoMarks.Count - steps, steps);
            var r = new Dictionary<string, object>();
            r["undone"] = steps;
            r["remaining"] = undoMarks.Count;
            r["note"] = "Object references from before the undo may be stale; query fresh ones.";
            return r;
        }

        // ------------------------------------------------------------------ ops build / exec

        private static string[] References()
        {
            var refs = new List<string>
            {
                "System.dll", "System.Core.dll", "System.Xml.dll", "System.Drawing.dll", "System.Windows.Forms.dll",
                "System.Web.Extensions.dll", "Microsoft.CSharp.dll",
                typeof(Session).Assembly.Location,
                typeof(UFSession).Assembly.Location,
                typeof(Host).Assembly.Location,
            };
            foreach (string name in new[] { "NXOpenUI", "NXOpen.Utilities" })
            {
                Assembly a = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == name);
                string path = a != null ? a.Location : Path.Combine(Path.GetDirectoryName(typeof(Session).Assembly.Location), name + ".dll");
                if (File.Exists(path)) refs.Add(path);
            }
            return refs.Distinct().ToArray();
        }

        private static Assembly Compile(string[] files, string[] sources, string name, string[] extraRefs, out string errors)
        {
            errors = null;
            string buildDir = Path.Combine(stateDir, "build");
            Directory.CreateDirectory(buildDir);
            var provider = new CSharpCodeProvider(new Dictionary<string, string> { { "CompilerVersion", "v4.0" } });
            var cp = new CompilerParameters();
            cp.GenerateInMemory = false;
            cp.IncludeDebugInformation = true;
            cp.OutputAssembly = Path.Combine(buildDir, name + ".dll");
            cp.CompilerOptions = "/nowarn:162,168,219,618,612,414,169,649";
            cp.ReferencedAssemblies.AddRange(References());
            if (extraRefs != null) cp.ReferencedAssemblies.AddRange(extraRefs);
            CompilerResults r = files != null ? provider.CompileAssemblyFromFile(cp, files) : provider.CompileAssemblyFromSource(cp, sources);
            var errs = r.Errors.Cast<CompilerError>().Where(x => !x.IsWarning).ToList();
            if (errs.Count > 0)
            {
                errors = string.Join("\n", errs.Take(25).Select(x =>
                    (string.IsNullOrEmpty(x.FileName) ? "" : Path.GetFileName(x.FileName)) + "(" + x.Line + "," + x.Column + "): " +
                    x.ErrorNumber + " " + x.ErrorText));
                return null;
            }
            return Assembly.LoadFrom(cp.OutputAssembly);
        }

        /// <summary>Compiles ops/*.cs and swaps them in. Returns null on success, else the errors.</summary>
        private static string BuildOps()
        {
            if (buildCounter == 0) CleanBuildDir();
            if (!Directory.Exists(opsDir))
            {
                lastBuildError = "ops directory not found: " + opsDir;
                Log(lastBuildError);
                return lastBuildError;
            }
            string[] files = Directory.GetFiles(opsDir, "*.cs").OrderBy(f => f).ToArray();
            buildCounter++;
            string errors;
            Assembly asm = Compile(files, null, "NxMcpOps_" + Process.GetCurrentProcess().Id + "_" + buildCounter, null, out errors);
            if (asm == null)
            {
                lastBuildError = errors;
                Log("ops build failed:\n" + errors);
                return errors;
            }
            var found = new Dictionary<string, MethodInfo>();
            var info = new Dictionary<string, OpAttribute>();
            foreach (Type t in asm.GetTypes())
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    var a = (OpAttribute)Attribute.GetCustomAttribute(m, typeof(OpAttribute));
                    if (a == null) continue;
                    found[m.Name] = m;
                    info[m.Name] = a;
                }
            }
            ops.Clear();
            opInfo.Clear();
            foreach (var kv in found) ops[kv.Key] = kv.Value;
            foreach (var kv in info) opInfo[kv.Key] = kv.Value;
            opsAssembly = asm;
            vars = new Dictionary<string, object>();
            lastBuildError = null;
            Log("ops built: " + ops.Count + " operations from " + files.Length + " files");
            return null;
        }

        private static void CleanBuildDir()
        {
            try
            {
                string buildDir = Path.Combine(stateDir, "build");
                if (!Directory.Exists(buildDir)) return;
                foreach (string f in Directory.GetFiles(buildDir))
                {
                    try { File.Delete(f); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            if (name == typeof(Host).Assembly.GetName().Name) return typeof(Host).Assembly;
            if (opsAssembly != null && name == opsAssembly.GetName().Name) return opsAssembly;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name == name) return a;
            }
            return null;
        }

        private static int execCounter;

        private static object Exec(Dictionary<string, object> p)
        {
            string code = P.ReqStr(p, "code");
            bool undo = P.Bool(p, "undo", true);
            IList extraUsings = P.List(p, "usings");
            execCounter++;
            string cls = "Snippet" + execCounter;
            var sb = new StringBuilder();
            foreach (string u in new[] { "System", "System.Collections", "System.Collections.Generic", "System.Linq", "System.IO", "System.Text",
                                         "NXOpen", "NXOpen.UF", "NXOpen.Features", "NXOpen.GeometricUtilities", "NxMcp" })
                sb.Append("using ").Append(u).Append(";\n");
            if (opsAssembly != null) sb.Append("using NxMcpOps;\n");
            if (extraUsings != null) foreach (object u in extraUsings) sb.Append("using ").Append(u).Append(";\n");
            sb.Append("namespace NxMcpExec {\npublic static class ").Append(cls).Append(" {\n");
            sb.Append("public static object Run(Ctx ctx, Dictionary<string, object> vars) {\n");
            sb.Append("Session session = ctx.Session; UFSession uf = ctx.UF; Part wp = ctx.Work;\n");
            sb.Append("#line 1 \"snippet\"\n");
            sb.Append(code).Append("\n");
            sb.Append("#line default\nreturn null;\n}\n}\n}\n");
            string errors;
            string[] extra = opsAssembly != null ? new[] { opsAssembly.Location } : null;
            Assembly asm = Compile(null, new[] { sb.ToString() }, "NxMcpExec_" + Process.GetCurrentProcess().Id + "_" + execCounter, extra, out errors);
            if (asm == null)
                throw new OpError("COMPILE_ERROR", "Snippet did not compile (C# 5, NXOpen).", "Lines are numbered from the start of your code.", errors);
            MethodInfo run = asm.GetType("NxMcpExec." + cls).GetMethod("Run");
            return RunOp("exec", undo, delegate(Ctx ctx)
            {
                var result = new Dictionary<string, object>();
                result["result"] = run.Invoke(null, new object[] { ctx, ctx.Vars });
                return result;
            });
        }

        private static Dictionary<string, object> HostInfo()
        {
            var r = new Dictionary<string, object>();
            r["host_version"] = Version;
            r["ops"] = ops.Count;
            r["ops_dir"] = opsDir;
            r["default_dir"] = defaultDir;
            r["state_dir"] = stateDir;
            r["undo_steps_available"] = undoMarks.Count;
            r["started"] = startedAt.ToString("s", CultureInfo.InvariantCulture);
            if (lastBuildError != null) r["ops_build_error"] = lastBuildError;
            return r;
        }

        private static object OpsList()
        {
            var list = new List<object>();
            foreach (var kv in ops.OrderBy(k => k.Key))
            {
                var d = new Dictionary<string, object>();
                d["name"] = kv.Key;
                d["undo"] = opInfo[kv.Key].Undo;
                d["doc"] = opInfo[kv.Key].Doc;
                list.Add(d);
            }
            var r = new Dictionary<string, object>();
            r["ops"] = list;
            r["builtins"] = new[] { "ping", "reload", "undo", "exec", "ops" };
            return r;
        }

        // ------------------------------------------------------------------ JSON conversion

        /// <summary>Turns results into JSON-friendly values; NX objects become short descriptions.</summary>
        public static object ToJsonable(object v, int depth)
        {
            if (depth > 12) return "...";
            if (v == null || v is string || v is bool || v is int || v is long || v is decimal) return v;
            if (v is double || v is float)
            {
                double d = Convert.ToDouble(v);
                if (double.IsNaN(d) || double.IsInfinity(d)) return null;
                return Math.Round(d, 6);
            }
            if (v is short || v is byte || v is uint || v is ulong) return Convert.ToInt64(v);
            if (v is Enum) return v.ToString();
            if (v is Tag) return (long)(uint)(Tag)v;
            if (v is Point3d) { var q = (Point3d)v; return new object[] { R(q.X), R(q.Y), R(q.Z) }; }
            if (v is Vector3d) { var q = (Vector3d)v; return new object[] { R(q.X), R(q.Y), R(q.Z) }; }
            if (v is Point2d) { var q = (Point2d)v; return new object[] { R(q.X), R(q.Y) }; }
            var dict = v as IDictionary;
            if (dict != null)
            {
                var o = new Dictionary<string, object>();
                foreach (DictionaryEntry e in dict) o[Convert.ToString(e.Key, CultureInfo.InvariantCulture)] = ToJsonable(e.Value, depth + 1);
                return o;
            }
            var nxo = v as NXObject;
            if (nxo != null) return Describe(nxo);
            var tagged = v as TaggedObject;
            if (tagged != null)
            {
                var o = new Dictionary<string, object>();
                o["type"] = tagged.GetType().Name;
                o["tag"] = (long)(uint)tagged.Tag;
                return o;
            }
            var seq = v as IEnumerable;
            if (seq != null)
            {
                var l = new List<object>();
                int count = 0;
                foreach (object x in seq)
                {
                    if (++count > 5000) { l.Add("... truncated"); break; }
                    l.Add(ToJsonable(x, depth + 1));
                }
                return l;
            }
            return v.ToString();
        }

        private static double R(double d) { return Math.Round(d, 6); }

        public static Dictionary<string, object> Describe(NXObject o)
        {
            var d = new Dictionary<string, object>();
            d["type"] = o.GetType().Name;
            try { if (!string.IsNullOrEmpty(o.Name)) d["name"] = o.Name; } catch (Exception) { }
            try { d["id"] = o.JournalIdentifier; } catch (Exception) { }
            d["tag"] = (long)(uint)o.Tag;
            return d;
        }

        // ------------------------------------------------------------------ misc

        public static void Log(string message)
        {
            try
            {
                if (stateDir == null) return;
                lock (LogLock)
                {
                    string path = Path.Combine(stateDir, "host.log");
                    if (File.Exists(path) && new FileInfo(path).Length > 4 * 1024 * 1024)
                    {
                        File.Copy(path, path + ".1", true);
                        File.Delete(path);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine);
                }
            }
            catch (Exception) { }
        }

        public static void SetStatus(string message)
        {
            try { UFSession.GetUFSession().Ui.SetStatus(message); } catch (Exception) { }
        }

        private static void Show(NXMessageBox.DialogType type, string message)
        {
            try { NXOpen.UI.GetUI().NXMessageBox.Show("NX MCP", type, message); } catch (Exception) { }
        }

        private static string Truncate(string s, int n)
        {
            return s == null || s.Length <= n ? s : s.Substring(0, n) + "...";
        }
    }
}
