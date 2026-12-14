// Windows Raw Input 消息循环：默认仅转发活动类别，显式开启时才转发 A–Z 虚拟键位。
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed class DshPetRawInput : NativeWindow
{
    private const int WmInput = 0x00ff;
    private const int WmClose = 0x0010;
    private const uint RidInput = 0x10000003;
    private const uint RidevInputSink = 0x100;
    private const uint RidevRemove = 1;
    private const int MouseButtonDownMask = 0x0155;
    private const int KeyBreakMask = 1;
    private const int BufferBytes = 64;
    private static readonly uint HeaderBytes = (uint)(8 + 2 * IntPtr.Size);

    private readonly IntPtr buffer = Marshal.AllocHGlobal(BufferBytes);
    private readonly Stream output = Console.OpenStandardOutput();
    private readonly bool showLetters;

    private DshPetRawInput(bool showLetters)
    {
        this.showLetters = showLetters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private static bool ConfigureDevices(uint flags, IntPtr target)
    {
        RawInputDevice[] devices = {
            new RawInputDevice { UsagePage = 1, Usage = 2, Flags = flags, Target = target },
            new RawInputDevice { UsagePage = 1, Usage = 6, Flags = flags, Target = target }
        };
        return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf(typeof(RawInputDevice)));
    }

    private void ReportActivity(IntPtr input)
    {
        uint bytes = BufferBytes;
        uint copied = GetRawInputData(input, RidInput, buffer, ref bytes, HeaderBytes);
        if (copied == uint.MaxValue || copied < HeaderBytes + 6) return;

        int type = Marshal.ReadInt32(buffer);
        if (type == 1 && (Marshal.ReadInt16(buffer, (int)HeaderBytes + 2) & KeyBreakMask) == 0)
        {
            byte activity = (byte)'K';
            // RAWKEYBOARD.VKey 位于有效载荷偏移 6；小写协议字节与普通 K/M 活动不冲突。
            if (showLetters && copied >= HeaderBytes + 8)
            {
                int key = Marshal.ReadInt16(buffer, (int)HeaderBytes + 6);
                if (key >= 'A' && key <= 'Z') activity = (byte)(key - 'A' + 'a');
            }
            output.WriteByte(activity);
        }
        else if (type == 0 && (Marshal.ReadInt16(buffer, (int)HeaderBytes + 4) & MouseButtonDownMask) != 0)
            output.WriteByte((byte)'M');
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmClose)
        {
            Application.ExitThread();
            return;
        }
        try
        {
            if (message.Msg == WmInput) ReportActivity(message.LParam);
        }
        catch (IOException)
        {
            Application.ExitThread();
        }
        finally
        {
            // 仍交给系统处理 WM_INPUT，前台原始输入消息需要 DefWindowProc 完成清理。
            base.WndProc(ref message);
        }
    }

    public static void Run(int parentPid, bool showLetters)
    {
        using (Process parent = Process.GetProcessById(parentPid))
        {
            if (parent.HasExited) return;
            DshPetRawInput receiver = new DshPetRawInput(showLetters);
            bool registered = false;
            try
            {
                receiver.CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE：不显示也不抢焦点。
                IntPtr handle = receiver.Handle;
                // 即使 Electron 被硬结束，也能退出消息循环并取消注册。
                parent.Exited += delegate { PostMessage(handle, WmClose, IntPtr.Zero, IntPtr.Zero); };
                parent.EnableRaisingEvents = true;
                if (parent.HasExited) return;
                registered = ConfigureDevices(RidevInputSink, handle);
                if (registered) Application.Run();
            }
            finally
            {
                if (registered) ConfigureDevices(RidevRemove, IntPtr.Zero);
                receiver.DestroyHandle();
                receiver.output.Dispose();
                Marshal.FreeHGlobal(receiver.buffer);
            }
        }
    }
}
