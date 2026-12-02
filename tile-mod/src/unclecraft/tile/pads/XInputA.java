package unclecraft.tile.pads;

import com.sun.jna.Library;
import com.sun.jna.Memory;
import com.sun.jna.Native;
import com.sun.jna.Pointer;

/**
 * Reads the A button of an XInput pad (Windows' Xbox controller API, user index 0-3) without opening it in SDL.
 * Two game processes holding the same pad open through SDL crash one of them (seen 2026-12-02 with Controllable's
 * own autoSelect too), so the waiting windows only read pads this way. XInput is made to be read by any process.
 * Minecraft ships JNA (for OSHI). Returns null where XInput isn't available (not Windows).
 */
final class XInputA {
    private interface XInput extends Library { int XInputGetState(int user, Pointer state); }

    private static XInput api;
    private static boolean tried;
    private static final Memory STATE = new Memory(16); // XINPUT_STATE: DWORD packet, WORD buttons, ...
    private static final int BUTTON_A = 0x1000;

    /** True/false = A down/up on that user index; null = can't tell (no XInput, or no pad there). */
    static Boolean aDown(int user) {
        if (!tried) {
            tried = true;
            for (String lib : new String[] { "xinput1_4", "xinput9_1_0" }) {
                try { api = Native.load(lib, XInput.class); break; } catch (Throwable ignored) { /* next */ }
            }
        }
        if (api == null || user < 0 || user > 3) return null;
        if (api.XInputGetState(user, STATE) != 0) return null; // ERROR_DEVICE_NOT_CONNECTED
        return (STATE.getShort(4) & BUTTON_A) != 0;
    }

    /** The XInput user index in an SDL pad key "path:xinput#N", else -1. */
    static int userOf(String key) {
        if (!key.startsWith("path:xinput#")) return -1;
        try { return Integer.parseInt(key.substring("path:xinput#".length())); } catch (NumberFormatException e) { return -1; }
    }
}
