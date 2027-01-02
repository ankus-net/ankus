using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ankus.IntegrationTests;

/// <summary>
/// Pauses and resumes a PostgreSQL process, so a test can let other processes act while it cannot run.
/// </summary>
/// <remarks>
/// Linux and macOS stop the process with <c>SIGSTOP</c> and continue it with <c>SIGCONT</c>. Windows suspends and
/// resumes every thread of the process.
/// </remarks>
internal static partial class BackendProcess
{
    /// <summary>
    /// Pauses a process until <see cref="Resume"/>.
    /// </summary>
    /// <param name="process">The process ID.</param>
    public static void Pause(int process) => Change(process, pause: true);

    /// <summary>
    /// Resumes a process that <see cref="Pause"/> paused.
    /// </summary>
    /// <param name="process">The process ID.</param>
    public static void Resume(int process) => Change(process, pause: false);

    private static void Change(int process, bool pause)
    {
        if (OperatingSystem.IsWindows())
        {
            using Process target = Process.GetProcessById(process);
            int status = pause ? NtSuspendProcess(target.SafeHandle) : NtResumeProcess(target.SafeHandle);
            Assert.AreEqual(0, status, $"Changing whether process {process} runs returned NTSTATUS 0x{status:X8}.");
            return;
        }

        ProcessStartInfo start = new("kill")
        {
            ArgumentList = { pause ? "-STOP" : "-CONT", process.ToString(CultureInfo.InvariantCulture) },
        };
        using Process kill = Process.Start(start) ?? throw new InvalidOperationException("kill did not start.");
        kill.WaitForExit();
        Assert.AreEqual(0, kill.ExitCode, $"kill {start.ArgumentList[0]} {process} failed.");
    }

    /// <summary>
    /// Suspends every thread of a process.
    /// </summary>
    /// <param name="process">A handle with suspend and resume access.</param>
    /// <returns>Zero, or the failure's NTSTATUS.</returns>
    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(SafeProcessHandle process);

    /// <summary>
    /// Resumes every thread of a process that <see cref="NtSuspendProcess"/> suspended.
    /// </summary>
    /// <param name="process">A handle with suspend and resume access.</param>
    /// <returns>Zero, or the failure's NTSTATUS.</returns>
    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(SafeProcessHandle process);
}
