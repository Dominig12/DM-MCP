using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

// Windows-only best-effort containment for host-owned child processes. The
// job handle is intentionally kept open for the lifetime of the host: when the
// host exits for any reason, the kernel closes it and terminates contained
// processes, including children suspended by the OS.
internal static class ProcessContainment
{
    private const uint JobObjectLimitKillOnJobClose=0x00002000;
    private const int JobObjectExtendedLimitInformation=9;
    private static readonly Lazy<IntPtr> job=new(CreateJob,LazyThreadSafetyMode.ExecutionAndPublication);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool SetInformationJobObject(IntPtr job,int informationClass,
        ref ExtendedLimitInformation information,uint informationLength);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static void Report(string message,int error)
    {
        try{Console.Error.WriteLine(message+": "+new Win32Exception(error).Message);}
        catch{}
    }
    private static IntPtr CreateJob()
    {
        var handle=CreateJobObjectW(IntPtr.Zero,null);
        if(handle==IntPtr.Zero){Report("Host child process job creation failed",Marshal.GetLastWin32Error());return IntPtr.Zero;}
        var information=new ExtendedLimitInformation();
        information.BasicLimitInformation.LimitFlags=JobObjectLimitKillOnJobClose;
        if(!SetInformationJobObject(handle,JobObjectExtendedLimitInformation,ref information,
            (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            Report("Host child process job limit configuration failed",Marshal.GetLastWin32Error());
            CloseHandle(handle);
            return IntPtr.Zero;
        }
        return handle;
    }
    internal static void Assign(Process process)
    {
        if(!OperatingSystem.IsWindows())return;
        try
        {
            var handle=job.Value;
            if(handle==IntPtr.Zero)return;
            if(!AssignProcessToJobObject(handle,process.Handle))
                Report("Host child process job assignment failed",Marshal.GetLastWin32Error());
        }
        catch(Exception e) when(e is InvalidOperationException or Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            try{Console.Error.WriteLine("Host child process containment unavailable: "+e.Message);}catch{}
        }
    }
}
