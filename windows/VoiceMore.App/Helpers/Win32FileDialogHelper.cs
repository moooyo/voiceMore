using System.Runtime.InteropServices;
using System.Text;

namespace VoiceMore.App.Helpers;

/// <summary>
/// Native Win32 common file open/save dialog wrapper (<c>comdlg32.dll</c>) that works
/// identically in both standard and elevated (Administrator) unpackaged WinUI 3 processes,
/// avoiding UWP <c>Windows.Storage.Pickers</c> broker <c>COMException</c> failures when elevated.
/// </summary>
internal static class Win32FileDialogHelper
{
    private const uint OFN_OVERWRITEPROMPT = 0x00000002u;
    private const uint OFN_NOCHANGEDIR = 0x00000008u;
    private const uint OFN_PATHMUSTEXIST = 0x00000800u;
    private const uint OFN_FILEMUSTEXIST = 0x00001000u;
    private const uint OFN_EXPLORER = 0x00080000u;
    private const int MaxFileBufferChars = 32_768;

    public static string? ShowOpenFileDialog(
        nint ownerHwnd,
        string filter,
        string? initialDirectory = null,
        string? title = null)
    {
        return RunFileDialog(
            isSave: false,
            ownerHwnd: ownerHwnd,
            filter: filter,
            defaultExtension: null,
            suggestedFileName: null,
            initialDirectory: initialDirectory,
            title: title);
    }

    public static string? ShowSaveFileDialog(
        nint ownerHwnd,
        string filter,
        string defaultExtension,
        string suggestedFileName,
        string? initialDirectory = null,
        string? title = null)
    {
        return RunFileDialog(
            isSave: true,
            ownerHwnd: ownerHwnd,
            filter: filter,
            defaultExtension: defaultExtension,
            suggestedFileName: suggestedFileName,
            initialDirectory: initialDirectory,
            title: title);
    }

    private static unsafe string? RunFileDialog(
        bool isSave,
        nint ownerHwnd,
        string filter,
        string? defaultExtension,
        string? suggestedFileName,
        string? initialDirectory,
        string? title)
    {
        char[] fileBuffer = new char[MaxFileBufferChars];
        if (!string.IsNullOrEmpty(suggestedFileName))
        {
            int copyLen = Math.Min(suggestedFileName.Length, fileBuffer.Length - 1);
            suggestedFileName.CopyTo(0, fileBuffer, 0, copyLen);
            fileBuffer[copyLen] = '\0';
        }

        // Win32 OPENFILENAME filter must be double-NUL terminated.
        string terminatedFilter = filter.EndsWith("\0\0", StringComparison.Ordinal)
            ? filter
            : filter.TrimEnd('\0') + "\0\0";

        string? cleanDefExt = string.IsNullOrWhiteSpace(defaultExtension)
            ? null
            : defaultExtension.TrimStart('.');

        fixed (char* pFile = fileBuffer)
        fixed (char* pFilter = terminatedFilter)
        fixed (char* pInitDir = initialDirectory)
        fixed (char* pTitle = title)
        fixed (char* pDefExt = cleanDefExt)
        {
            OPENFILENAMEW ofn = new()
            {
                LStructSize = (uint)sizeof(OPENFILENAMEW),
                HwndOwner = ownerHwnd,
                LpstrFilter = pFilter,
                NFilterIndex = 1,
                LpstrFile = pFile,
                NMaxFile = (uint)fileBuffer.Length,
                LpstrInitialDir = string.IsNullOrEmpty(initialDirectory) ? null : pInitDir,
                LpstrTitle = string.IsNullOrEmpty(title) ? null : pTitle,
                LpstrDefExt = string.IsNullOrEmpty(cleanDefExt) ? null : pDefExt,
                Flags = isSave
                    ? OFN_EXPLORER | OFN_NOCHANGEDIR | OFN_PATHMUSTEXIST | OFN_OVERWRITEPROMPT
                    : OFN_EXPLORER | OFN_NOCHANGEDIR | OFN_PATHMUSTEXIST | OFN_FILEMUSTEXIST,
            };

            bool ok = isSave ? GetSaveFileNameW(ref ofn) : GetOpenFileNameW(ref ofn);
            if (!ok)
            {
                return null;
            }

            int nullIndex = Array.IndexOf(fileBuffer, '\0');
            int len = nullIndex >= 0 ? nullIndex : fileBuffer.Length;
            return len > 0 ? new string(fileBuffer, 0, len) : null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct OPENFILENAMEW
    {
        public uint LStructSize;
        public nint HwndOwner;
        public nint HInstance;
        public char* LpstrFilter;
        public char* LpstrCustomFilter;
        public uint NMaxCustFilter;
        public uint NFilterIndex;
        public char* LpstrFile;
        public uint NMaxFile;
        public char* LpstrFileTitle;
        public uint NMaxFileTitle;
        public char* LpstrInitialDir;
        public char* LpstrTitle;
        public uint Flags;
        public ushort NFileOffset;
        public ushort NFileExtension;
        public char* LpstrDefExt;
        public nint LCustData;
        public nint LpfnHook;
        public char* LpTemplateName;
        public nint PvReserved;
        public uint DwReserved;
        public uint FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileNameW(ref OPENFILENAMEW lpofn);
}
