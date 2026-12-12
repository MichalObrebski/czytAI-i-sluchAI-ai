using System.Runtime.InteropServices;

namespace czytAI_i_sluchAI_ai.Mcp;

/// <summary>
/// Gives the MCP server working standard streams when it is started from a terminal.
/// </summary>
/// <remarks>
/// The app is a Windows (GUI) program, so Windows gives it no console. An MCP client starts it
/// with pipes, which work without one. Started from cmd or PowerShell (e.g. <c>dotnet run --mcp</c>),
/// it receives the terminal's console handles but is not attached to that console, so reading
/// standard input ends at once and the server exits without a word. Attaching to the parent's
/// console and reopening the console streams fixes that; pipes and files are left alone.
/// </remarks>
internal static class ConsoleAttacher
{
    private const int AttachParentProcess = -1;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileTypePipe = 0x0003;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);

    [DllImport("kernel32.dll")]
    private static extern bool SetStdHandle(int stdHandle, IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    /// <summary>
    /// Attaches to the parent's console when any standard stream is not a pipe or a file.
    /// Must run before anything uses <see cref="Console"/>, which keeps the streams it opens.
    /// </summary>
    /// <returns>True when the process is now attached to a terminal's console.</returns>
    public static bool AttachToParentConsoleIfNeeded()
    {
        bool anyConsoleStream = !IsPipeOrFile(StdInputHandle) || !IsPipeOrFile(StdOutputHandle) || !IsPipeOrFile(StdErrorHandle);
        if (!anyConsoleStream || !AttachConsole(AttachParentProcess))
        {
            // All redirected (an MCP client), or there is no parent console (e.g. Explorer).
            return false;
        }

        ReopenIfConsole(StdInputHandle, "CONIN$", GenericRead | GenericWrite);
        ReopenIfConsole(StdOutputHandle, "CONOUT$", GenericRead | GenericWrite);
        ReopenIfConsole(StdErrorHandle, "CONOUT$", GenericRead | GenericWrite);
        return true;
    }

    private static bool IsPipeOrFile(int stdHandle)
    {
        uint type = GetFileType(GetStdHandle(stdHandle));
        return type is FileTypePipe or FileTypeDisk;
    }

    /// <summary>
    /// Replaces a handle the process inherited but could not use with a fresh one to the
    /// console it is now attached to. Redirected streams keep their pipe or file.
    /// </summary>
    private static void ReopenIfConsole(int stdHandle, string device, uint access)
    {
        if (IsPipeOrFile(stdHandle))
        {
            return;
        }

        IntPtr handle = CreateFile(device, access, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle != new IntPtr(-1))
        {
            SetStdHandle(stdHandle, handle);
        }
    }
}
