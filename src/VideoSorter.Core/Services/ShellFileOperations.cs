using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace VideoSorter.Core.Services;

// Implements spec §4.6: Shell API Wrapper for sending files to the Windows Recycle Bin
public static class ShellFileOperations
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    // Implements spec §4.6: Sends file or directory paths to the Windows Recycle Bin using Shell API (FOF_ALLOWUNDO)
    public static bool SendToRecycleBin(IEnumerable<string> paths, bool silent = true)
    {
        if (paths == null) throw new ArgumentNullException(nameof(paths));

        var validPaths = paths.Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p))).ToList();
        if (validPaths.Count == 0) return true;

        // SHFileOperation expects a double-null terminated string list
        string pFromStr = string.Join('\0', validPaths) + "\0\0";
        IntPtr pFromPtr = IntPtr.Zero;

        try
        {
            pFromPtr = Marshal.StringToHGlobalUni(pFromStr);

            ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION;
            if (silent)
            {
                flags |= FOF_SILENT | FOF_NOERRORUI;
            }

            var shf = new SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = pFromPtr,
                pTo = IntPtr.Zero,
                fFlags = flags,
                fAnyOperationsAborted = false,
                hNameMappings = IntPtr.Zero,
                lpszProgressTitle = IntPtr.Zero
            };

            int result = SHFileOperation(ref shf);
            return result == 0 && !shf.fAnyOperationsAborted;
        }
        finally
        {
            if (pFromPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pFromPtr);
            }
        }
    }
}
