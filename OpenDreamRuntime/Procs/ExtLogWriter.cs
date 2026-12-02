using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenDreamRuntime.Procs;

/// <summary>
/// Makes a library's log_write calls (rust_g's log file writer) from a thread of their own.
/// <para>
/// rust_g appends to the log file from the calling thread, in about twenty small writes per line. On a busy disk,
/// or with a virus scanner looking at every write, one log line could hold the game for hundreds of milliseconds.
/// The game needs no answer from log_write, so the call is queued and made in order by one writer thread;
/// log_close_all goes through the same thread and waits, because rust_g keeps its open files per thread.
/// </para>
/// </summary>
internal static unsafe class ExtLogWriter {
    /// <summary>The opendream.ext_log_thread cvar.</summary>
    public static bool Enabled = true;

    private sealed class QueuedCall(nint entryPoint, string[] arguments, bool waitedFor) {
        public readonly nint EntryPoint = entryPoint; // 0: nothing to call, only a mark in the queue
        public readonly string[] Arguments = arguments;
        public readonly ManualResetEventSlim? Done = waitedFor ? new ManualResetEventSlim() : null;
        public string? Result;
    }

    private static readonly BlockingCollection<QueuedCall> Queue = new();
    private static readonly object StartLock = new();
    private static Thread? _thread;

    /// <summary>Whether a call to this function is made by the writer thread.</summary>
    public static bool Handles(string procName) {
        return Enabled && procName is "log_write" or "log_close_all";
    }

    /// <summary>
    /// Makes the call on the writer thread, after every call queued before it. A log_write returns at once with
    /// no result (the game reads none); anything else waits for the call and returns its result.
    /// </summary>
    public static string? Call(string procName, nint entryPoint, string[] arguments) {
        EnsureThread();

        var call = new QueuedCall(entryPoint, arguments, waitedFor: procName != "log_write");
        Queue.Add(call);
        if (call.Done == null)
            return null;

        call.Done.Wait();
        call.Done.Dispose();
        return call.Result;
    }

    /// <summary>Calls a library function that takes strings and returns a string, on this thread.</summary>
    public static string? Invoke(nint entryPoint, string[] arguments) {
        var function = (delegate* unmanaged[Cdecl]<int, byte**, byte*>)entryPoint;
        var argV = stackalloc nint[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
            argV[i] = 0;

        try {
            for (var i = 0; i < arguments.Length; i++)
                argV[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);

            var result = function(arguments.Length, (byte**)argV);
            return result == null ? null : Marshal.PtrToStringUTF8((nint)result);
        } finally {
            for (var i = 0; i < arguments.Length; i++) {
                if (argV[i] != 0)
                    Marshal.ZeroFreeCoTaskMemUTF8(argV[i]);
            }
        }
    }

    private static void EnsureThread() {
        if (_thread != null)
            return;

        lock (StartLock) {
            if (_thread != null)
                return;

            _thread = new Thread(Run) { IsBackground = true, Name = "Game log writer" };
            _thread.Start();

            // A background thread dies with the process: write what is still queued first
            AppDomain.CurrentDomain.ProcessExit += (_, _) => WaitUntilWritten(TimeSpan.FromSeconds(5));
        }
    }

    private static void WaitUntilWritten(TimeSpan limit) {
        if (Thread.CurrentThread == _thread)
            return;

        var mark = new QueuedCall(0, [], waitedFor: true);
        Queue.Add(mark);
        mark.Done!.Wait(limit);
    }

    private static void Run() {
        foreach (var call in Queue.GetConsumingEnumerable()) {
            try {
                if (call.EntryPoint != 0)
                    call.Result = Invoke(call.EntryPoint, call.Arguments);
            } catch (Exception) {
                // A log line is lost; the game goes on
            }

            try {
                call.Done?.Set();
            } catch (ObjectDisposedException) {
                // Its waiter gave up
            }
        }
    }
}
