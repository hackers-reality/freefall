using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Freefall.Desktop
{
    // A job owns both Python and the Rust client. Stop, a window close or a
    // desktop crash releases the last job handle and ends the whole request.
    sealed class Session : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Limits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint Priority, SchedulingClass;
            public ulong Reads, Writes, Other, BytesRead, BytesWritten, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits info, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        readonly SafeFileHandle job;
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        public bool Stopped { get; private set; }
        public static readonly string Directory = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string Runtime = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles), @"Freefall\brain\python\python.exe");

        public Session()
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(limits)))
            {
                var error = new Win32Exception();
                job.Dispose();
                throw error;
            }
        }

        public void Stop()
        {
            Stopped = true;
            Dispose();
        }

        public void Dispose() { job.Dispose(); }

        public async Task<bool> Start(object request, Action<string, string> update)
        {
            // The working directory and arguments are fixed. Text and API keys
            // travel as a single UTF-8 message over the child's anonymous pipe.
            var start = new ProcessStartInfo(Runtime, "-I -B -u bridge.py") {
                WorkingDirectory = Directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables.Clear();
            foreach (string key in new[] { "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "COMSPEC", "PROGRAMFILES",
                "PATHEXT", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "USERPROFILE", "TEMP", "TMP",
                "APPDATA", "LOCALAPPDATA" })
            {
                string value = Environment.GetEnvironmentVariable(key);
                if (!string.IsNullOrEmpty(value)) start.EnvironmentVariables[key] = value;
            }
            using (var child = Process.Start(start))
            {
                // The worker cannot spawn the client until it reads our request.
                if (!AssignProcessToJobObject(job, child.Handle))
                {
                    var error = new Win32Exception();
                    child.Kill();
                    throw error;
                }
                child.BeginErrorReadLine(); // Drain diagnostics; they can contain private session data.
                byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(request) + "\n");
                try { await child.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length); }
                finally
                {
                    Array.Clear(bytes, 0, bytes.Length);
                    child.StandardInput.Close();
                }
                string line;
                bool completed = false;
                while ((line = await child.StandardOutput.ReadLineAsync()) != null)
                {
                    if (Stopped) continue;
                    var item = json.Deserialize<Dictionary<string, string>>(line);
                    update(item["kind"], item["text"]);
                    if (item["kind"] == "done") completed = true;
                }
                await Task.Run(() => child.WaitForExit());
                return !Stopped && child.ExitCode == 0 && completed;
            }
        }
    }
}
