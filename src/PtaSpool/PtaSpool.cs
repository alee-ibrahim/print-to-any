// PtaSpool.cs - Windows spooler interop for print-to-any.
//
// Capture side : read a held job's raw spool bytes and the DEVMODE it was
//                submitted with.
// Release side : re-inject those bytes into a different queue under an explicit
//                datatype AND an explicit page setup.
//
// The DEVMODE handling is the part that is easy to get wrong. StartDocPrinter
// takes no DEVMODE, so a naive re-inject renders against the DESTINATION
// queue's defaults - a landscape document silently comes out portrait, duplex
// is lost, and so on. Page setup has to be pushed in via OpenPrinter's
// PRINTER_DEFAULTS instead.
//
// A DEVMODE is also only partly portable. The public fields (orientation,
// paper size, duplex, copies, colour...) are defined by Windows, but the
// dmDriverExtra tail is private to the driver that produced it and is
// meaningless to any other. So we never copy a DEVMODE blob between drivers -
// we read the public fields from the source and stamp them onto a DEVMODE that
// the destination driver produced for itself.
//
// Spooler interop patterns adapted from FollowMeFree (MIT):
// https://github.com/m1k3mac/FollowMeFree

// Compiled two ways: as PtaSpool.csproj (referenced by the agent and the server)
// and via Add-Type from tools\Spike-CaptureReinject.ps1.
//
// Windows PowerShell 5.1's Add-Type uses the OLD C# compiler, so this file must
// stay free of modern syntax and directives - no `#nullable`, no string
// interpolation, no expression-bodied members, no target-typed `new()`. Nullable
// analysis is switched off in the csproj instead.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class PtaSpool
{
    // ------------------------------------------------------------- winspool

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenPrinterW")]
    private static extern bool OpenPrinterWithDefaults(string pPrinterName, out IntPtr phPrinter,
        ref PRINTER_DEFAULTS pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ReadPrinter(IntPtr hPrinter, byte[] pBuf, int cbBuf, out int pcRead);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetJob(IntPtr hPrinter, uint JobId, uint Level, IntPtr pJob,
        uint cbBuf, out uint pcbNeeded);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumJobs(IntPtr hPrinter, uint FirstJob, uint NoJobs, uint Level,
        IntPtr pJob, uint cbBuf, out uint pcbNeeded, out uint pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetJob(IntPtr hPrinter, uint JobId, uint Level, IntPtr pJob, uint Command);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartDocPrinter(IntPtr hPrinter, int level, ref DOC_INFO_1 pDocInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DocumentProperties(IntPtr hWnd, IntPtr hPrinter, string pDeviceName,
        IntPtr pDevModeOutput, IntPtr pDevModeInput, int fMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOC_INFO_1
    {
        public string pDocName;
        public string pOutputFile;
        public string pDatatype;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_DEFAULTS
    {
        public IntPtr pDatatype;
        public IntPtr pDevMode;
        public int DesiredAccess;
    }

    /// <summary>Level 1 - no DEVMODE, but cheap to enumerate in bulk.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOB_INFO_1
    {
        public uint JobId;
        public string pPrinterName;
        public string pMachineName;
        public string pUserName;
        public string pDocument;
        public string pDatatype;
        public string pStatus;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMs;
    }

    /// <summary>Level 2 - carries pDevMode, which is why capture uses it.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOB_INFO_2
    {
        public uint JobId;
        public string pPrinterName;
        public string pMachineName;
        public string pUserName;
        public string pDocument;
        public string pNotifyName;
        public string pDatatype;
        public string pPrintProcessor;
        public string pParameters;
        public string pDriverName;
        public IntPtr pDevMode;
        public string pStatus;
        public IntPtr pSecurityDescriptor;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint StartTime;
        public uint UntilTime;
        public uint TotalPages;
        public uint Size;
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMs;
        public uint Time;
        public uint PagesPrinted;
    }

    private const int PRINTER_ACCESS_USE = 0x00000008;

    private const uint JOB_CONTROL_DELETE = 5;

    /// <summary>Job is still being written by the application. Its bytes are
    /// incomplete, so it must not be captured yet.</summary>
    public const uint JOB_STATUS_SPOOLING = 0x00000008;
    public const uint JOB_STATUS_DELETING = 0x00000004;
    public const uint JOB_STATUS_ERROR    = 0x00000002;

    // DocumentProperties fMode
    private const int DM_OUT_BUFFER = 2;   // aka DM_COPY   - driver fills our buffer
    private const int DM_IN_BUFFER  = 8;   // aka DM_MODIFY - driver validates ours

    // DEVMODE.dmFields
    private const int DM_ORIENTATION  = 0x00000001;
    private const int DM_PAPERSIZE    = 0x00000002;
    private const int DM_PAPERLENGTH  = 0x00000004;
    private const int DM_PAPERWIDTH   = 0x00000008;
    private const int DM_COPIES       = 0x00000100;
    private const int DM_DEFAULTSOURCE= 0x00000200;
    private const int DM_COLOR        = 0x00000800;
    private const int DM_DUPLEX       = 0x00001000;
    private const int DM_COLLATE      = 0x00008000;
    private const int DM_FORMNAME     = 0x00010000;

    // Byte offsets into DEVMODEW. Poked directly rather than via a struct so the
    // driver-private tail after the public block is never disturbed.
    private const int OFF_DM_SIZE        = 68;
    private const int OFF_DM_DRIVEREXTRA = 70;
    private const int OFF_DM_FIELDS      = 72;
    private const int OFF_ORIENTATION    = 76;
    private const int OFF_PAPERSIZE      = 78;
    private const int OFF_PAPERLENGTH    = 80;
    private const int OFF_PAPERWIDTH     = 82;
    private const int OFF_SCALE          = 84;
    private const int OFF_COPIES         = 86;
    private const int OFF_DEFAULTSOURCE  = 88;
    private const int OFF_PRINTQUALITY   = 90;
    private const int OFF_COLOR          = 92;
    private const int OFF_DUPLEX         = 94;
    private const int OFF_COLLATE        = 100;
    private const int OFF_FORMNAME       = 102;   // 32 WCHARs

    // ----------------------------------------------------------- public DTOs

    public class JobSummary
    {
        public int JobId;
        public string Document, UserName;
        public uint Status, TotalPages;

        /// <summary>Bytes are incomplete while the app is still writing.</summary>
        public bool IsSpooling { get { return (Status & JOB_STATUS_SPOOLING) != 0; } }
        public bool IsDeleting { get { return (Status & JOB_STATUS_DELETING) != 0; } }
    }

    public class JobDetail
    {
        public int JobId;
        public string PrinterName, MachineName, UserName, Document, Datatype;
        public string PrintProcessor, DriverName, StatusText;
        public uint TotalPages, Size;
        public PageSetup Setup;      // null when the job carried no DEVMODE
    }

    /// <summary>The portable, public subset of a DEVMODE. Safe to move between
    /// drivers; the driver-private tail deliberately is not carried.</summary>
    public class PageSetup
    {
        public int Fields;           // dmFields bitmask as submitted
        public short Orientation;    // 1 = portrait, 2 = landscape
        public short PaperSize;      // DMPAPER_* (9 = A4, 8 = A3, ...)
        public short PaperLength;    // tenths of a mm, for custom sizes
        public short PaperWidth;
        public short Scale;
        public short Copies;
        public short DefaultSource;
        public short PrintQuality;
        public short Color;          // 1 = mono, 2 = colour
        public short Duplex;         // 1 = simplex, 2 = vertical, 3 = horizontal
        public short Collate;
        public string FormName;

        public bool Has(int flag) { return (Fields & flag) != 0; }

        public string Describe()
        {
            string o = Orientation == 2 ? "landscape" : Orientation == 1 ? "portrait" : "?";
            string d = Duplex == 2 ? "duplex-long" : Duplex == 3 ? "duplex-short"
                     : Duplex == 1 ? "simplex" : "?";
            string c = Color == 2 ? "colour" : Color == 1 ? "mono" : "?";
            return string.Format("{0}, paper={1} ({2}), {3}, {4}, copies={5}",
                o, PaperSize, string.IsNullOrEmpty(FormName) ? "?" : FormName, d, c, Copies);
        }
    }

    // -------------------------------------------------------------- capture

    /// <summary>Reads JOB_INFO_2, including the DEVMODE the job was submitted
    /// with. Level 2 rather than 1 precisely because level 1 has no DEVMODE.</summary>
    public static JobDetail GetJobDetail(string printerName, int jobId)
    {
        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
                throw new InvalidOperationException("OpenPrinter('" + printerName + "'): Win32 "
                    + Marshal.GetLastWin32Error());

            uint needed;
            GetJob(hPrinter, (uint)jobId, 2, IntPtr.Zero, 0, out needed);
            if (needed == 0) return null;

            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetJob(hPrinter, (uint)jobId, 2, buffer, needed, out needed))
                    throw new InvalidOperationException("GetJob(level 2, job " + jobId + "): Win32 "
                        + Marshal.GetLastWin32Error());

                JOB_INFO_2 ji = (JOB_INFO_2)Marshal.PtrToStructure(buffer, typeof(JOB_INFO_2));

                return new JobDetail {
                    JobId = (int)ji.JobId,
                    PrinterName = ji.pPrinterName,
                    MachineName = ji.pMachineName,
                    UserName = ji.pUserName,
                    Document = ji.pDocument,
                    Datatype = ji.pDatatype,
                    PrintProcessor = ji.pPrintProcessor,
                    DriverName = ji.pDriverName,
                    StatusText = ji.pStatus,
                    TotalPages = ji.TotalPages,
                    Size = ji.Size,
                    Setup = ji.pDevMode == IntPtr.Zero ? null : ReadPageSetup(ji.pDevMode)
                };
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }

    /// <summary>
    /// Job ids currently held in a queue, with their status flags.
    /// Enumerated at level 1 - cheap and enough to decide what is ready. Call
    /// GetJobDetail per id afterwards for the DEVMODE, which level 1 lacks.
    /// </summary>
    public static JobSummary[] EnumJobIds(string printerName, int max = 512)
    {
        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
                throw new InvalidOperationException("OpenPrinter('" + printerName + "'): Win32 "
                    + Marshal.GetLastWin32Error());

            uint needed, returned;
            EnumJobs(hPrinter, 0, (uint)max, 1, IntPtr.Zero, 0, out needed, out returned);
            if (needed == 0) return new JobSummary[0];

            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumJobs(hPrinter, 0, (uint)max, 1, buffer, needed, out needed, out returned))
                    throw new InvalidOperationException("EnumJobs('" + printerName + "'): Win32 "
                        + Marshal.GetLastWin32Error());

                JobSummary[] result = new JobSummary[returned];
                int stride = Marshal.SizeOf(typeof(JOB_INFO_1));
                for (int i = 0; i < returned; i++)
                {
                    JOB_INFO_1 ji = (JOB_INFO_1)Marshal.PtrToStructure(
                        new IntPtr(buffer.ToInt64() + i * stride), typeof(JOB_INFO_1));
                    result[i] = new JobSummary {
                        JobId = (int)ji.JobId,
                        Document = ji.pDocument,
                        UserName = ji.pUserName,
                        Status = ji.Status,
                        TotalPages = ji.TotalPages
                    };
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }

    /// <summary>Removes a job from the queue. Called only after the bytes have
    /// been handed off successfully - a failed upload must leave the job in
    /// place, because the paused queue is our retry buffer.</summary>
    public static void DeleteJob(string printerName, int jobId)
    {
        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
                throw new InvalidOperationException("OpenPrinter('" + printerName + "'): Win32 "
                    + Marshal.GetLastWin32Error());

            if (!SetJob(hPrinter, (uint)jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE))
                throw new InvalidOperationException("SetJob(DELETE, job " + jobId + "): Win32 "
                    + Marshal.GetLastWin32Error());
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }

    private static PageSetup ReadPageSetup(IntPtr pDevMode)
    {
        return new PageSetup {
            Fields        = Marshal.ReadInt32(pDevMode, OFF_DM_FIELDS),
            Orientation   = Marshal.ReadInt16(pDevMode, OFF_ORIENTATION),
            PaperSize     = Marshal.ReadInt16(pDevMode, OFF_PAPERSIZE),
            PaperLength   = Marshal.ReadInt16(pDevMode, OFF_PAPERLENGTH),
            PaperWidth    = Marshal.ReadInt16(pDevMode, OFF_PAPERWIDTH),
            Scale         = Marshal.ReadInt16(pDevMode, OFF_SCALE),
            Copies        = Marshal.ReadInt16(pDevMode, OFF_COPIES),
            DefaultSource = Marshal.ReadInt16(pDevMode, OFF_DEFAULTSOURCE),
            PrintQuality  = Marshal.ReadInt16(pDevMode, OFF_PRINTQUALITY),
            Color         = Marshal.ReadInt16(pDevMode, OFF_COLOR),
            Duplex        = Marshal.ReadInt16(pDevMode, OFF_DUPLEX),
            Collate       = Marshal.ReadInt16(pDevMode, OFF_COLLATE),
            FormName      = Marshal.PtrToStringUni(new IntPtr(pDevMode.ToInt64() + OFF_FORMNAME), 32)
                                   .TrimEnd('\0')
        };
    }

    /// <summary>Opening "Queue, Job N" yields a handle whose ReadPrinter stream
    /// is that job's spooled bytes. Requires the job to be fully spooled.</summary>
    public static byte[] ReadJobBytes(string printerName, int jobId)
    {
        string jobHandleName = printerName + ", Job " + jobId;
        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(jobHandleName, out hPrinter, IntPtr.Zero))
                throw new InvalidOperationException("OpenPrinter('" + jobHandleName + "'): Win32 "
                    + Marshal.GetLastWin32Error() + ". Job must be fully spooled and the queue paused.");

            byte[] buffer = new byte[65536];
            using (MemoryStream ms = new MemoryStream())
            {
                int read;
                while (ReadPrinter(hPrinter, buffer, buffer.Length, out read) && read > 0)
                    ms.Write(buffer, 0, read);
                return ms.ToArray();
            }
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }

    // -------------------------------------------------------------- release

    /// <summary>
    /// Re-injects spool bytes into a queue under an explicit datatype, optionally
    /// applying a captured page setup.
    ///
    /// Pass setup = null to accept the destination queue's defaults - which is
    /// what silently turns a landscape document portrait.
    /// </summary>
    public static int SendBytes(string printerName, byte[] data, string docName,
                                string datatype, PageSetup setup)
    {
        IntPtr hDevMode = IntPtr.Zero;
        try
        {
            if (setup != null)
                hDevMode = BuildDevModeFor(printerName, setup);

            IntPtr hPrinter = IntPtr.Zero;
            bool opened;

            if (hDevMode != IntPtr.Zero)
            {
                // Page setup can only be attached at OpenPrinter time - there is
                // no DEVMODE parameter on StartDocPrinter.
                PRINTER_DEFAULTS defaults = new PRINTER_DEFAULTS {
                    pDatatype = IntPtr.Zero,
                    pDevMode = hDevMode,
                    DesiredAccess = PRINTER_ACCESS_USE
                };
                opened = OpenPrinterWithDefaults(printerName, out hPrinter, ref defaults);
            }
            else
            {
                opened = OpenPrinter(printerName, out hPrinter, IntPtr.Zero);
            }

            if (!opened)
                throw new InvalidOperationException("OpenPrinter('" + printerName + "'): Win32 "
                    + Marshal.GetLastWin32Error());

            try
            {
                DOC_INFO_1 di = new DOC_INFO_1 {
                    pDocName = docName, pOutputFile = null, pDatatype = datatype
                };

                if (!StartDocPrinter(hPrinter, 1, ref di))
                    throw new InvalidOperationException("StartDocPrinter(datatype '" + datatype
                        + "'): Win32 " + Marshal.GetLastWin32Error()
                        + ". A rejected datatype means the destination print processor cannot consume this spool format.");

                int written;
                try
                {
                    if (!StartPagePrinter(hPrinter))
                        throw new InvalidOperationException("StartPagePrinter: Win32 " + Marshal.GetLastWin32Error());

                    IntPtr p = Marshal.AllocCoTaskMem(data.Length);
                    try
                    {
                        Marshal.Copy(data, 0, p, data.Length);
                        if (!WritePrinter(hPrinter, p, data.Length, out written))
                            throw new InvalidOperationException("WritePrinter: Win32 " + Marshal.GetLastWin32Error());
                    }
                    finally { Marshal.FreeCoTaskMem(p); }

                    if (!EndPagePrinter(hPrinter))
                        throw new InvalidOperationException("EndPagePrinter: Win32 " + Marshal.GetLastWin32Error());

                    if (written != data.Length)
                        throw new InvalidOperationException("Partial write: " + written + " of " + data.Length + " bytes.");
                }
                finally
                {
                    if (!EndDocPrinter(hPrinter))
                        throw new InvalidOperationException("EndDocPrinter: Win32 " + Marshal.GetLastWin32Error());
                }

                return written;
            }
            finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
        }
        finally { if (hDevMode != IntPtr.Zero) Marshal.FreeHGlobal(hDevMode); }
    }

    /// <summary>
    /// Asks the destination driver for its own DEVMODE, stamps the portable
    /// fields from the captured setup onto it, then hands it back to the driver
    /// to validate. Never copies a foreign driver's private data.
    /// Caller frees the returned buffer.
    /// </summary>
    private static IntPtr BuildDevModeFor(string printerName, PageSetup setup)
    {
        IntPtr hPrinter = IntPtr.Zero;
        if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
            throw new InvalidOperationException("OpenPrinter('" + printerName + "') for DEVMODE: Win32 "
                + Marshal.GetLastWin32Error());
        try
        {
            int size = DocumentProperties(IntPtr.Zero, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0)
                throw new InvalidOperationException("DocumentProperties sizing failed for '" + printerName
                    + "': Win32 " + Marshal.GetLastWin32Error());

            IntPtr dm = Marshal.AllocHGlobal(size);
            bool ok = false;
            try
            {
                if (DocumentProperties(IntPtr.Zero, hPrinter, printerName, dm, IntPtr.Zero, DM_OUT_BUFFER) < 0)
                    throw new InvalidOperationException("DocumentProperties(DM_OUT_BUFFER) failed: Win32 "
                        + Marshal.GetLastWin32Error());

                int fields = Marshal.ReadInt32(dm, OFF_DM_FIELDS);

                // Only carry across fields the source actually set.
                if (setup.Has(DM_ORIENTATION)) {
                    Marshal.WriteInt16(dm, OFF_ORIENTATION, setup.Orientation);
                    fields |= DM_ORIENTATION;
                }
                if (setup.Has(DM_PAPERSIZE) && setup.PaperSize > 0) {
                    Marshal.WriteInt16(dm, OFF_PAPERSIZE, setup.PaperSize);
                    fields |= DM_PAPERSIZE;
                }
                if (setup.Has(DM_PAPERLENGTH) && setup.PaperLength > 0) {
                    Marshal.WriteInt16(dm, OFF_PAPERLENGTH, setup.PaperLength);
                    fields |= DM_PAPERLENGTH;
                }
                if (setup.Has(DM_PAPERWIDTH) && setup.PaperWidth > 0) {
                    Marshal.WriteInt16(dm, OFF_PAPERWIDTH, setup.PaperWidth);
                    fields |= DM_PAPERWIDTH;
                }
                if (setup.Has(DM_COPIES) && setup.Copies > 0) {
                    Marshal.WriteInt16(dm, OFF_COPIES, setup.Copies);
                    fields |= DM_COPIES;
                }
                if (setup.Has(DM_DUPLEX) && setup.Duplex > 0) {
                    Marshal.WriteInt16(dm, OFF_DUPLEX, setup.Duplex);
                    fields |= DM_DUPLEX;
                }
                if (setup.Has(DM_COLOR) && setup.Color > 0) {
                    Marshal.WriteInt16(dm, OFF_COLOR, setup.Color);
                    fields |= DM_COLOR;
                }
                if (setup.Has(DM_COLLATE) && setup.Collate > 0) {
                    Marshal.WriteInt16(dm, OFF_COLLATE, setup.Collate);
                    fields |= DM_COLLATE;
                }
                // dmDefaultSource is a tray index and means different things on
                // different hardware - deliberately not carried across.

                if (setup.Has(DM_FORMNAME) && !string.IsNullOrEmpty(setup.FormName)) {
                    WriteFixedString(dm, OFF_FORMNAME, setup.FormName, 32);
                    fields |= DM_FORMNAME;
                }

                Marshal.WriteInt32(dm, OFF_DM_FIELDS, fields);

                // Let the driver validate and normalise what we just wrote -
                // it may clamp an unsupported paper size or duplex mode.
                if (DocumentProperties(IntPtr.Zero, hPrinter, printerName, dm, dm,
                                       DM_IN_BUFFER | DM_OUT_BUFFER) < 0)
                    throw new InvalidOperationException("DocumentProperties(DM_IN_BUFFER) failed: Win32 "
                        + Marshal.GetLastWin32Error());

                ok = true;
                return dm;
            }
            finally { if (!ok) Marshal.FreeHGlobal(dm); }
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }

    private static void WriteFixedString(IntPtr basePtr, int offset, string value, int maxChars)
    {
        char[] chars = new char[maxChars];
        int n = Math.Min(value.Length, maxChars - 1);
        for (int i = 0; i < n; i++) chars[i] = value[i];
        for (int i = 0; i < maxChars; i++)
            Marshal.WriteInt16(basePtr, offset + i * 2, i < n ? (short)chars[i] : (short)0);
    }

    /// <summary>Reports what page setup a queue would use by default. Useful for
    /// showing the drift a re-inject without a DEVMODE would cause.</summary>
    public static PageSetup GetQueueDefaultSetup(string printerName)
    {
        IntPtr hPrinter = IntPtr.Zero;
        if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
            throw new InvalidOperationException("OpenPrinter('" + printerName + "'): Win32 "
                + Marshal.GetLastWin32Error());
        try
        {
            int size = DocumentProperties(IntPtr.Zero, hPrinter, printerName, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0) return null;
            IntPtr dm = Marshal.AllocHGlobal(size);
            try
            {
                if (DocumentProperties(IntPtr.Zero, hPrinter, printerName, dm, IntPtr.Zero, DM_OUT_BUFFER) < 0)
                    return null;
                return ReadPageSetup(dm);
            }
            finally { Marshal.FreeHGlobal(dm); }
        }
        finally { if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter); }
    }
}
