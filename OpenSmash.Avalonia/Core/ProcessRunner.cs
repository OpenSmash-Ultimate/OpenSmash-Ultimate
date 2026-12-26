using System.Diagnostics;

namespace OpenSmash.Core;

public static class ProcessRunner
{
    static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(4);

    public static async Task<int> Run(Command command, Action<string> line, CancellationToken cancellation,
        bool game = false, string? logPath = null, Action<StreamWriter>? inputReady = null,
        IReadOnlyDictionary<string,string>? environment = null, Action<Process>? started = null)
    {
        var info = command.StartInfo(capture: true);
        if (game) foreach (string name in Commands.ClearedGameVariables) info.Environment.Remove(name);
        if (game && command.Environment != null) foreach (var entry in command.Environment) info.Environment[entry.Key] = entry.Value;
        if(environment!=null)foreach(var entry in environment)info.Environment[entry.Key]=entry.Value;
        using var process = new Process { StartInfo = info };
        if(logPath!=null)Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
        using var log = logPath == null ? null : new StreamWriter(logPath, false) { AutoFlush = true };
        object gate = new(); bool left = false;
        if (!process.Start()) throw new InvalidOperationException("The process could not start.");
        using var job = game ? null : WholeJob.Of(process);
        started?.Invoke(process);
        if(inputReady==null) process.StandardInput.Close();
        else {process.StandardInput.AutoFlush=true;inputReady(process.StandardInput);}
        // (65530092, 0.5.7 on Linux: a child of the tree that is not ours to end - "Operation not permitted" - threw
        // Win32Exception out of the cancellation and crashed the launcher; the process itself is then ended alone)
        using var registration = cancellation.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception || e is AggregateException || e is NotSupportedException)
            {
                try { process.Kill(); } catch (Exception) { }
            }
            job?.End();
        });
        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is string text)
            {
                lock (gate) { if (left) return; log?.WriteLine(text); line(text); }
            }
        }
        var said = Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError)); var exited = process.WaitForExitAsync();
        // (a helper that left the tree, such as a compiler's own server, can keep the output open after a stop: not waited for long)
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); using var end = cancellation.Register(() => stopped.TrySetResult());
        async Task AfterStop() { await stopped.Task; await Task.WhenAny(Task.WhenAll(said, exited), Task.Delay(StopPatience)); }
        await await Task.WhenAny(Task.WhenAll(said, exited), AfterStop());
        lock (gate) left = cancellation.IsCancellationRequested;
        cancellation.ThrowIfCancellationRequested();
        return process.ExitCode;
    }
}
