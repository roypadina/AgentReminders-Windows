using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentReminders;

/// <summary>A hidden command in a job from its first instruction. Closing the host while it runs ends the whole job.</summary>
internal sealed class ProcessTree : IDisposable
{
    private readonly StartedProgram? program;
    private readonly Process? unix;
    private readonly SafeWaitHandle? job;
    private readonly AnonymousPipeServerStream? pipe;

    private ProcessTree(StartedProgram program, SafeWaitHandle job, AnonymousPipeServerStream pipe) =>
        (this.program, this.job, this.pipe) = (program, job, pipe);
    private ProcessTree(Process unix) => this.unix = unix;

    internal static ProcessTree Start(IReadOnlyList<string> line, string cwd, IReadOnlyDictionary<string, string> env)
    {
        if (!OperatingSystem.IsWindows())
        {
            // .NET cannot set a process group. exec keeps its PID; Perl never interprets the command.
            const string group = "setpgrp(0,0) or die $!; open(STDIN,'<','/dev/null') && open(STDERR,'>&',STDOUT) or exit 126; exec {$ARGV[0]} @ARGV; exit 127";
            var info = StartedProgram.Info(["/usr/bin/perl", "-e", group, .. line], cwd, env);
            info.RedirectStandardOutput = true;
            return new(Process.Start(info)!);
        }

        var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        try
        {
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            var job = StartedProgram.NewJob();
            try
            {
                var child = StartedProgram.StartHidden(line, cwd, env, job, input.ClientSafePipeHandle,
                    output.ClientSafePipeHandle, output.ClientSafePipeHandle);
                output.DisposeLocalCopyOfClientHandle();
                return new(child, job, output);
            }
            catch
            {
                job.Dispose();
                throw;
            }
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    internal bool Exited => program?.Wait(TimeSpan.Zero) ?? unix!.HasExited;
    internal int ExitCode => program?.ExitCode ?? unix!.ExitCode;

    /// <summary>Reads only what's available. A background child can hold the pipe after the initial process exits.</summary>
    internal unsafe int Read(byte[] buffer)
    {
        if (pipe is not null)
        {
            if (!PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, out var available, 0))
            {
                if (Marshal.GetLastPInvokeError() == 109) return -1;  // ERROR_BROKEN_PIPE
                throw new Win32Exception();
            }
            return available == 0 ? 0 : pipe.Read(buffer, 0, Math.Min(available, buffer.Length));
        }
        var stream = (PipeStream)unix!.StandardOutput.BaseStream;
        var fd = new PollFd { Descriptor = stream.SafePipeHandle.DangerousGetHandle().ToInt32(), Events = 1 };  // POLLIN
        if (Poll(ref fd, 1, 0) <= 0) return 0;
        fixed (byte* target = buffer)
        {
            var read = ReadUnix(fd.Descriptor, target, (nuint)buffer.Length);
            return read == 0 ? -1 : read < 0 ? 0 : (int)read;
        }
    }

    internal void Stop()
    {
        if (job is not null) StartedProgram.EndJob(job);
        else if (StartedProgram.Signal(-unix!.Id, 9) != 0 && !unix.HasExited)
            try { unix.Kill(); } catch (InvalidOperationException) { }
    }

    /// <summary>The command itself has ended: what it opened stays, also when the app quits.</summary>
    internal void CommandFinished()
    {
        if (job is not null) StartedProgram.LetGo(job);
    }

    public void Dispose()
    {
        pipe?.Dispose();
        job?.Dispose();
        program?.Dispose();
        unix?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        internal int Descriptor;
        internal short Events, Returned;
    }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fd, uint count, int milliseconds);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern unsafe nint ReadUnix(int fd, byte* buffer, nuint count);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, int size, nint read, out int available, nint left);
}

/// <summary>One started program. On Windows with what .NET has no words for: a new console, minimized without the focus, a job from the first moment.</summary>
internal sealed class StartedProgram : IDisposable
{
    private readonly SafeWaitHandle? handle;
    private readonly Process? process;

    private StartedProgram(int pid, SafeWaitHandle? handle, Process? process) => (Pid, this.handle, this.process) = (pid, handle, process);

    internal int Pid { get; }

    /// <summary>In a console window of its own on Windows. `keep`: minimized, and the focus stays where it is.</summary>
    /// <param name="command">Its first word is the full path of a program. Throws `Win32Exception`.</param>
    internal static StartedProgram Start(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, bool keep = false)
    {
        if (OperatingSystem.IsWindows()) return Create(command, cwd, env, NewConsole, keep ? ShowMinimizedInactive : ShowNormal, null, []);
        var info = Info(command, cwd, env);
        var process = Process.Start(info)!;
        return new(process.Id, null, process);
    }

    /// <summary>Without a window, in `job`, with these three files; no other handle of ours goes along.</summary>
    internal static StartedProgram StartHidden(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, SafeWaitHandle job, params SafePipeHandle[] files) =>
        Create(command, cwd, env, NoWindow, null, job, files);

    /// <summary>For a start in this console: arguments as a list, no shell, exactly these variables.</summary>
    internal static ProcessStartInfo Info(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo(command[0], command.Skip(1)) { UseShellExecute = false, WorkingDirectory = cwd };
        info.Environment.Clear();
        foreach (var (name, value) in env) info.Environment[name] = value;
        return info;
    }

    /// <summary>False: `limit` passed.</summary>
    internal bool Wait(TimeSpan limit)
    {
        var time = (int)Math.Min(limit.TotalMilliseconds, int.MaxValue);
        return handle is not null ? WaitForSingleObject(handle, (uint)time) == 0 : process!.WaitForExit(time);
    }

    /// <summary>After its end.</summary>
    internal int ExitCode => handle is null ? process!.ExitCode : GetExitCodeProcess(handle, out var code) ? code : throw new Win32Exception();

    public void Dispose()
    {
        handle?.Dispose();
        process?.Dispose();
    }

    /// <summary>The host owns the only job handle. Windows closes it even when the host crashes.</summary>
    internal static SafeWaitHandle NewJob()
    {
        var job = CreateJobObject(0, 0);
        var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!job.IsInvalid && SetJobLimits(job, limits)) return job;
        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }

    private static unsafe bool SetJobLimits(SafeWaitHandle job, JobLimits limits) =>
        SetInformationJobObject(job, 9, &limits, (uint)sizeof(JobLimits)); // JobObjectExtendedLimitInformation

    internal static void LetGo(SafeWaitHandle job) => SetJobLimits(job, default);

    internal static void EndJob(SafeWaitHandle job) => _ = TerminateJobObject(job, 137);

    private const uint NewConsole = 0x10, NoWindow = 0x0800_0000, UnicodeEnvironment = 0x400, Extended = 0x80000;
    private const ushort ShowNormal = 1, ShowMinimizedInactive = 7;

    private static unsafe StartedProgram Create(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, uint flags, ushort? show, SafeWaitHandle? job,
        SafePipeHandle[] files)
    {
        var info = new StartupInfo { Size = sizeof(StartupInfo) };
        if (show is { } way) (info.Flags, info.Show) = (0x1, way);  // STARTF_USESHOWWINDOW
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(null, 2, 0, ref size);
        var list = (byte*)NativeMemory.Alloc(size);
        var handles = stackalloc nint[3];
        var jobs = stackalloc nint[1];
        var held = false;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw new Win32Exception();
            info.Attributes = list;
            if (job is not null)
            {
                job.DangerousAddRef(ref held);
                jobs[0] = job.DangerousGetHandle();
                for (var i = 0; i < 3; i++) handles[i] = files[i].DangerousGetHandle();
                (info.Input, info.Output, info.Errors) = (handles[0], handles[1], handles[2]);
                info.Flags |= 0x100;  // STARTF_USESTDHANDLES
                var handleCount = handles[1] == handles[2] ? 2 : 3;
                if (!UpdateProcThreadAttribute(list, 0, 0x2000D, jobs, (nuint)sizeof(nint), 0, 0) ||  // PROC_THREAD_ATTRIBUTE_JOB_LIST
                    !UpdateProcThreadAttribute(list, 0, 0x20002, handles, (nuint)(handleCount * sizeof(nint)), 0, 0)) throw new Win32Exception();  // …_HANDLE_LIST
            }
            var line = (CommandLine.Join(command) + '\0').ToCharArray();  // Windows writes in it
            fixed (char* text = line)
                if (!CreateProcess(command[0], text, 0, 0, job is not null, flags | UnicodeEnvironment | Extended, Block(env), cwd, in info, out var made)) throw new Win32Exception();
                else
                {
                    new SafeWaitHandle(made.Thread, true).Dispose();
                    return new(made.Pid, new(made.Process, true), null);
                }
        }
        finally
        {
            if (held) job!.DangerousRelease();
            if (info.Attributes is not null) DeleteProcThreadAttributeList(list);
            NativeMemory.Free(list);
            GC.KeepAlive(files);
        }
    }

    /// <summary>`name=value`, a zero after each and one more at the end, sorted as Windows wants it.</summary>
    private static string Block(IReadOnlyDictionary<string, string> env) =>
        string.Concat(env.Where(x => x.Key.Length > 0 && !x.Key.Contains('=') && !x.Key.Contains('\0') && !x.Value.Contains('\0'))
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}={x.Value}\0")) + "\0";

    /// <summary>Unix: to a process, or with a minus to its group. 0 = sent.</summary>
    [DllImport("libc", EntryPoint = "kill")]
    internal static extern int Signal(int pid, int signal);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StartupInfo
    {
        internal int Size;
        internal nint Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Fill;
        internal uint Flags;
        internal ushort Show, More;
        internal nint MoreData, Input, Output, Errors;
        internal byte* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal int Pid, ThreadID;
    }

    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateProcess(string program, char* line, nint security, nint threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, string environment,
        string folder, in StartupInfo info, out ProcessInformation made);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool InitializeProcThreadAttributeList(byte* list, int count, uint flags, ref nuint size);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool UpdateProcThreadAttribute(byte* list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);

    [DllImport("kernel32")]
    private static extern unsafe void DeleteProcThreadAttributeList(byte* list);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        internal long PerProcessUserTime, PerJobUserTime;
        internal uint LimitFlags;
        internal nuint MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcessLimit;
        internal nuint Affinity;
        internal uint PriorityClass, SchedulingClass;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetInformationJobObject(SafeWaitHandle job, int infoClass, JobLimits* limits, uint size);

    [DllImport("kernel32", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeWaitHandle CreateJobObject(nint security, nint name);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeWaitHandle job, uint code);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint code);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);
}
