using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ShiftConvert
{
    internal sealed class InspectInfo
    {
        public bool Supported { get; set; }
        public string Path { get; set; }
        public string Name { get; set; }
        public string SourceExt { get; set; }
        public string Category { get; set; }
        public string[] Targets { get; set; }
        public int BatchCount { get; set; }
    }

    internal sealed class ConvertResult
    {
        public bool Ok { get; set; }
        public string OutputPath { get; set; }
        public string Message { get; set; }
        public string Error { get; set; }
    }

    internal sealed class WorkerClient : IDisposable
    {
        private readonly string _pythonExe;
        private readonly string _workerScript;
        private readonly object _ioLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private Process _proc;
        private StreamWriter _stdin;
        private StreamReader _stdout;
        private bool _disposed;

        public WorkerClient(string baseDir)
        {
            string venvPy = Path.Combine(baseDir, ".venv", "Scripts", "python.exe");
            _pythonExe = File.Exists(venvPy) ? venvPy : "python";
            _workerScript = Path.Combine(baseDir, "converter_worker.py");
            EnsureStarted();
        }

        private void EnsureStarted()
        {
            if (_disposed) return;
            if (_proc != null && !_proc.HasExited) return;

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _pythonExe;
            psi.Arguments = string.Format("\"{0}\"", _workerScript);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            _proc = Process.Start(psi);
            _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false));
            _stdin.AutoFlush = true;
            _stdout = _proc.StandardOutput;
        }

        private Dictionary<string, object> SendRequest(Dictionary<string, object> payload)
        {
            lock (_ioLock)
            {
                EnsureStarted();
                string line = _json.Serialize(payload);
                _stdin.WriteLine(line);
                string respLine = _stdout.ReadLine();
                if (string.IsNullOrEmpty(respLine))
                {
                    try { _proc.Kill(); } catch { }
                    _proc = null;
                    EnsureStarted();
                    _stdin.WriteLine(line);
                    respLine = _stdout.ReadLine();
                }
                if (string.IsNullOrEmpty(respLine))
                {
                    throw new InvalidOperationException("Conversion worker returned empty response.");
                }
                return _json.Deserialize<Dictionary<string, object>>(respLine);
            }
        }

        public void WarmUpAsync()
        {
            Task.Run(delegate
            {
                try
                {
                    Dictionary<string, object> req = new Dictionary<string, object>();
                    req["id"] = Guid.NewGuid().ToString("N");
                    req["action"] = "ping";
                    SendRequest(req);
                }
                catch { }
            });
        }

        public InspectInfo Inspect(string[] paths)
        {
            if (paths == null || paths.Length == 0) return new InspectInfo { Supported = false };
            Dictionary<string, object> req = new Dictionary<string, object>();
            req["id"] = Guid.NewGuid().ToString("N");
            req["action"] = "inspect";
            req["paths"] = paths;

            Dictionary<string, object> resp = SendRequest(req);
            InspectInfo info = new InspectInfo();
            info.Supported = GetBool(resp, "supported");
            if (!info.Supported) return info;

            info.Path = GetString(resp, "path");
            info.Name = GetString(resp, "name");
            info.SourceExt = GetString(resp, "source_ext");
            info.Category = GetString(resp, "category");
            info.BatchCount = GetInt(resp, "batch_count", 1);

            object rawTargets;
            if (resp.TryGetValue("targets", out rawTargets) && rawTargets != null)
            {
                object[] arr = rawTargets as object[];
                if (arr != null)
                {
                    string[] t = new string[arr.Length];
                    for (int i = 0; i < arr.Length; i++) t[i] = Convert.ToString(arr[i]);
                    info.Targets = t;
                }
                else
                {
                    System.Collections.ArrayList list = rawTargets as System.Collections.ArrayList;
                    if (list != null)
                    {
                        string[] t = new string[list.Count];
                        for (int i = 0; i < list.Count; i++) t[i] = Convert.ToString(list[i]);
                        info.Targets = t;
                    }
                }
            }
            if (info.Targets == null) info.Targets = new string[0];
            return info;
        }

        public Task<ConvertResult> ConvertAsync(string[] paths, string targetExt, string outDir)
        {
            return Task.Run(delegate
            {
                try
                {
                    Dictionary<string, object> req = new Dictionary<string, object>();
                    req["id"] = Guid.NewGuid().ToString("N");
                    req["action"] = "convert";
                    req["paths"] = paths;
                    req["target"] = targetExt;
                    if (!string.IsNullOrEmpty(outDir)) req["out_dir"] = outDir;

                    Dictionary<string, object> resp = SendRequest(req);
                    return new ConvertResult
                    {
                        Ok = GetBool(resp, "ok"),
                        OutputPath = GetString(resp, "output_path"),
                        Message = GetString(resp, "message"),
                        Error = GetString(resp, "error")
                    };
                }
                catch (Exception ex)
                {
                    return new ConvertResult { Ok = false, Error = ex.Message };
                }
            });
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null && Convert.ToBoolean(v);
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : null;
        }

        private static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToInt32(v) : def;
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                if (_stdin != null) _stdin.Close();
            }
            catch { }
            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    if (!_proc.WaitForExit(350)) _proc.Kill();
                }
            }
            catch { }
        }
    }
}
