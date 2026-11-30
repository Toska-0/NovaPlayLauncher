using System.Runtime.InteropServices;

namespace NovaPlay.Services;

public class XInputService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_BATTERY_INFORMATION
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint dwUserIndex, ref XINPUT_STATE pState);

    // Ordinal 100 = XInputGetStateEx (also exposes Guide button 0x0400)
    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint XInputGetStateEx(uint dwUserIndex, ref XINPUT_STATE pState);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, ref XINPUT_BATTERY_INFORMATION pBatteryInfo);

    public record GamepadSnapshot(
        bool Connected,
        ushort Buttons,
        double LeftX,
        double LeftY,
        double RightX,
        double RightY,
        bool LeftTrigger,
        bool RightTrigger,
        int BatteryPercent, // -1 = wired/unknown, 0/33/66/100
        bool IsWired
    );

    public GamepadSnapshot PollFirstConnected()
    {
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                var state = new XINPUT_STATE();
                uint res;
                try { res = XInputGetStateEx(i, ref state); }
                catch { res = XInputGetState(i, ref state); }

                if (res == 0)
                {
                    var gp = state.Gamepad;
                    var (pct, wired) = GetBattery(i);
                    return new GamepadSnapshot(
                        Connected: true,
                        Buttons: gp.wButtons,
                        LeftX: NormalizeThumb(gp.sThumbLX),
                        LeftY: NormalizeThumb(gp.sThumbLY),
                        RightX: NormalizeThumb(gp.sThumbRX),
                        RightY: NormalizeThumb(gp.sThumbRY),
                        LeftTrigger: gp.bLeftTrigger > 120,
                        RightTrigger: gp.bRightTrigger > 120,
                        BatteryPercent: pct,
                        IsWired: wired
                    );
                }
            }
        }
        catch { }

        return new GamepadSnapshot(false, 0, 0, 0, 0, 0, false, false, -1, false);
    }

    private static (int pct, bool wired) GetBattery(uint index)
    {
        try
        {
            var info = new XINPUT_BATTERY_INFORMATION();
            if (XInputGetBatteryInformation(index, 0, ref info) == 0)
            {
                // BatteryType: 0=Disconnected, 1=Wired, 2=Alkaline, 3=NiMH
                if (info.BatteryType == 1) return (100, true);
                if (info.BatteryType == 2 || info.BatteryType == 3)
                {
                    int pct = info.BatteryLevel switch
                    {
                        0 => 10,
                        1 => 35,
                        2 => 70,
                        _ => 100
                    };
                    return (pct, false);
                }
            }
        }
        catch { }
        return (-1, false);
    }

    private static double NormalizeThumb(short value)
    {
        double norm = value / 32767.0;
        return Math.Abs(norm) < 0.28 ? 0.0 : Math.Clamp(norm, -1.0, 1.0);
    }
}
