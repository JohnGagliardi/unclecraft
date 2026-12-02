package unclecraft.tile.pads;

import com.mrcrayfish.controllable.Controllable;
import com.mrcrayfish.controllable.client.input.AdaptiveControllerManager;
import com.mrcrayfish.controllable.client.input.Controller;
import com.mrcrayfish.controllable.client.input.MultiController;
import net.minecraft.client.Minecraft;
import net.minecraft.network.chat.Component;
import org.lwjgl.sdl.SDLGamepad;
import org.lwjgl.sdl.SDLJoystick;
import org.lwjgl.sdl.SDLKeyboard;
import org.lwjgl.sdl.SDLScancode;
import org.lwjgl.sdl.SDLStdinc;
import org.lwjgl.sdl.SDL_GUID;
import org.lwjgl.system.MemoryStack;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.io.StringReader;
import java.io.StringWriter;
import java.nio.ByteBuffer;
import java.nio.IntBuffer;
import java.nio.channels.FileChannel;
import java.nio.channels.FileLock;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.util.*;

/**
 * UncleCraft split-screen: hands each game window its own controller. Started with -Dunclecraft.pads.player=N (this
 * window's player number, 1-4) and -Dunclecraft.pads.file=<path> (one file all the windows of this split-screen share;
 * the app empties it before the first window starts). Without them this does nothing.
 *
 * Every window shows "Player N: press A on your controller"; the next A press on a controller nobody has taken goes to
 * the lowest-numbered window still waiting (a window whose player has used WASD goes last: that's a keyboard player).
 * Each window reads every free pad's A button through XInput (never by opening the pad in SDL: two processes with the
 * same pad open in SDL crash), and the shared file, under a file lock, says which pad each player took, so no pad
 * goes to two windows. So only XInput (Xbox-style) pads on Windows can be claimed this way. The pad is then made this
 * window's Controllable controller, exactly as if picked in Select Controller, and rumbles once.
 *
 * A pad is known across the windows by its SDL device path (XInput slot or HID path; the same in every process), else
 * its GUID and player index. If the pad goes away for 5 s (battery, Bluetooth sleep) the claim is dropped and the
 * window asks for A again. Picking a pad by hand in Controllable's menu still works: the window keeps that one.
 */
public final class PadClaim {
    private static final Logger LOG = LoggerFactory.getLogger("unclecraft_pads");
    private static final long ALIVE_MS = 10_000, MISSING_MS = 5000;
    private static PadClaim instance;
    private static boolean parsed, broken;

    private final int me;
    private final Path file;
    private String myKey;                 // the pad this window has (null = still waiting)
    private long missingSince;
    private boolean keyboard;             // this window's player used WASD: offered pads last
    private int ticks;
    private final Set<String> unreadable = new HashSet<>();      // pads we can't read A on (logged once)
    private final Set<Integer> armed = new HashSet<>();         // seen with A up since we started listening
    private Integer pressed;                                     // A went down on this pad; claimed on release
    private Map<Integer, String> lastPads = Map.of();
    private Properties shared = new Properties();                // last read of the shared file

    private PadClaim(int me, Path file) { this.me = me; this.file = file; }

    /** Called at the end of every Minecraft.tick(). Never throws. */
    public static void tick() {
        if (broken) return;
        try {
            if (!parsed) {
                parsed = true;
                String p = System.getProperty("unclecraft.pads.player"), f = System.getProperty("unclecraft.pads.file");
                if (p == null || f == null || f.isBlank()) return;
                int n = Integer.parseInt(p.trim());
                if (n < 1 || n > 4) throw new IllegalArgumentException("player must be 1-4");
                instance = new PadClaim(n, Path.of(f));
                LOG.info("UncleCraft pads: this window is player {}; claims in {}", n, f);
            }
            if (instance != null) instance.run();
        } catch (Throwable e) {
            broken = true; // e.g. Controllable missing or changed: the Select Controller menu still works
            LOG.warn("UncleCraft pads: turned off for this game", e);
        }
    }

    private void run() throws Exception {
        AdaptiveControllerManager m = Controllable.getControllerManager();
        if (m == null) return;
        Minecraft mc = Minecraft.getInstance();
        ticks++;
        Map<Integer, String> pads = currentPads();
        if (!pads.equals(lastPads)) { logPads(pads); lastPads = pads; }
        if (!keyboard && mc.isWindowActive() && wasdDown()) {
            keyboard = true;
            LOG.info("UncleCraft pads: player {} used the keyboard; other screens get pads first", me);
        }

        Controller active = m.getActiveController();
        Integer activeId = active != null && !(active instanceof MultiController) && active.getJid() instanceof Integer i
            && pads.containsKey(i) ? i : null;

        if (myKey != null) {
            Integer id = idOf(myKey, pads);
            if (activeId != null && !activeId.equals(id)) {
                adopt(pads.get(activeId), "picked in Controllable's menu"); // a hand-picked pad wins
            } else if (id != null) {
                missingSince = 0;
                if (activeId == null) m.setActiveController(m.createController(0, id)); // back after a reconnect
            } else if (missingSince == 0) {
                missingSince = System.currentTimeMillis();
            } else if (System.currentTimeMillis() - missingSince > MISSING_MS) {
                LOG.info("UncleCraft pads: player {}'s controller is gone; asking for A again", me);
                myKey = null;
                missingSince = 0;
                withFile(true);
            }
        } else if (activeId != null) {
            adopt(pads.get(activeId), "picked in Controllable's menu");
        } else {
            listen(m, pads);
        }
        if (myKey != null) stopListening();
        if (ticks % 10 == 0) withFile(true);
        if (ticks % 40 == 1 && myKey == null && mc.player != null) hint(mc, prompt(pads));
    }

    // ---- waiting for A ----

    /** Watches A on every free pad. Never opens a pad in SDL (see XInputA): pads that aren't XInput pads (not Xbox
     *  style, or not Windows) can't be claimed this way; their players pick them in Select Controller. */
    private void listen(AdaptiveControllerManager m, Map<Integer, String> pads) throws Exception {
        Set<String> taken = takenByOthers();
        armed.removeIf(id -> !pads.containsKey(id) || taken.contains(pads.get(id)));
        if (pressed != null && !armed.contains(pressed)) pressed = null;
        for (var e : pads.entrySet()) {
            int id = e.getKey();
            if (taken.contains(e.getValue())) continue;
            Boolean down = XInputA.aDown(XInputA.userOf(e.getValue()));
            if (down == null) {
                if (unreadable.add(e.getValue()))
                    LOG.info("UncleCraft pads: can't read A on {} without opening it; pick it in Select Controller", e.getValue());
                continue;
            }
            if (!down) {
                armed.add(id);
                if (Integer.valueOf(id).equals(pressed)) { pressed = null; onPress(m, id, e.getValue()); }
            } else if (armed.contains(id) && pressed == null) {
                pressed = id;
            }
        }
    }

    /** A was pressed and let go on a free pad. It's ours only if we're the next window waiting. */
    private void onPress(AdaptiveControllerManager m, int id, String key) throws Exception {
        try (FileChannel ch = FileChannel.open(file, StandardOpenOption.CREATE, StandardOpenOption.READ, StandardOpenOption.WRITE);
             FileLock ignored = ch.lock()) {
            shared = read(ch);
            touch(shared);
            if (nextWaiting() != me || takenByOthers().contains(key)) return; // another window's turn: it takes it
            myKey = key;
            shared.setProperty("pad." + me, key);
            write(ch, shared);
        }
        Controller c = m.createController(0, id);
        m.setActiveController(c);
        LOG.info("UncleCraft pads: player {} took controller {} ({})", me, id, key);
        try { c.rumble(0.6f, 0.6f, 400); } catch (Throwable ignored) { /* no rumble */ }
        Minecraft mc = Minecraft.getInstance();
        if (mc.player != null) hint(mc, "Player " + me + ": this controller is yours");
    }

    private void adopt(String key, String why) throws Exception {
        if (key.equals(myKey)) return;
        myKey = key;
        missingSince = 0;
        LOG.info("UncleCraft pads: player {} has controller {} ({})", me, key, why);
        withFile(true);
    }

    private String prompt(Map<Integer, String> pads) {
        if (pads.isEmpty()) return "Player " + me + ": turn on a controller, then press A";
        int next = nextWaiting();
        if (next == me) return "Player " + me + ": press A on your controller";
        return "Player " + next + " presses A first, then player " + me;
    }

    /** The window that gets the next A press: alive, no pad yet, keyboard players last, then lowest number. */
    private int nextWaiting() {
        long now = System.currentTimeMillis();
        int best = me;
        boolean bestKb = keyboard;
        for (int p = 1; p <= 4; p++) {
            if (p == me) continue;
            String alive = shared.getProperty("alive." + p);
            if (alive == null || shared.getProperty("pad." + p) != null) continue;
            try { if (now - Long.parseLong(alive) > ALIVE_MS) continue; } catch (NumberFormatException e) { continue; }
            boolean kb = shared.getProperty("kb." + p) != null;
            if ((kb ? 1 : 0) < (bestKb ? 1 : 0) || ((kb == bestKb) && p < best)) { best = p; bestKb = kb; }
        }
        return best;
    }

    private Set<String> takenByOthers() {
        Set<String> s = new HashSet<>();
        for (int p = 1; p <= 4; p++) {
            if (p == me) continue;
            String k = shared.getProperty("pad." + p);
            if (k != null) s.add(k);
        }
        return s;
    }

    private void stopListening() {
        armed.clear();
        pressed = null;
    }

    // ---- the pads SDL sees, by a key that is the same in every game window ----

    private static Map<Integer, String> currentPads() {
        IntBuffer ids = SDLJoystick.SDL_GetJoysticks();
        if (ids == null) return Map.of();
        Map<Integer, String> out = new TreeMap<>();
        try {
            for (int i = 0; i < ids.limit(); i++) {
                int id = ids.get(i);
                if (SDLGamepad.SDL_IsGamepad(id)) out.put(id, keyOf(id));
            }
        } finally {
            SDLStdinc.SDL_free(ids);
        }
        // Two pads with the same key (no path, same GUID, no player index): number them in SDL's order. That order
        // can differ between windows, so it's logged; it hasn't been seen with Xbox pads (they have an XInput slot).
        Map<String, Integer> seen = new HashMap<>();
        for (var e : out.entrySet()) {
            int n = seen.merge(e.getValue(), 1, Integer::sum);
            if (n > 1) {
                LOG.warn("UncleCraft pads: two controllers look the same ({}); telling them apart by order", e.getValue());
                e.setValue(e.getValue() + "#" + n);
            }
        }
        return out;
    }

    private static String keyOf(int id) {
        String path = SDLGamepad.SDL_GetGamepadPathForID(id);
        if (path != null && !path.isBlank()) return "path:" + path.toLowerCase(Locale.ROOT);
        StringBuilder sb = new StringBuilder("guid:");
        try (MemoryStack st = MemoryStack.stackPush()) {
            SDL_GUID g = SDLGamepad.SDL_GetGamepadGUIDForID(id, SDL_GUID.malloc(st));
            for (int i = 0; i < 16; i++) sb.append(String.format("%02x", g.data(i) & 0xff));
        }
        return sb.append(":p").append(SDLGamepad.SDL_GetGamepadPlayerIndexForID(id)).toString();
    }

    private static Integer idOf(String key, Map<Integer, String> pads) {
        for (var e : pads.entrySet()) if (e.getValue().equals(key)) return e.getKey();
        return null;
    }

    private void logPads(Map<Integer, String> pads) {
        StringBuilder sb = new StringBuilder();
        for (var e : pads.entrySet())
            sb.append("\n  ").append(e.getKey()).append(": ").append(SDLGamepad.SDL_GetGamepadNameForID(e.getKey())).append(" = ").append(e.getValue());
        LOG.info("UncleCraft pads: player {} sees {} controller(s){}", me, pads.size(), sb);
    }

    private static boolean wasdDown() {
        ByteBuffer k = SDLKeyboard.SDL_GetKeyboardState();
        if (k == null) return false;
        for (int sc : new int[] { SDLScancode.SDL_SCANCODE_W, SDLScancode.SDL_SCANCODE_A, SDLScancode.SDL_SCANCODE_S, SDLScancode.SDL_SCANCODE_D })
            if (sc < k.limit() && k.get(sc) != 0) return true;
        return false;
    }

    private static void hint(Minecraft mc, String text) {
        mc.gui.hud.setOverlayMessage(Component.literal(text), false);
    }

    // ---- the shared file: alive.N (time), pad.N (key), kb.N ----

    /** Reads the shared file; with update, also writes this window's own entries back. */
    private void withFile(boolean update) {
        try (FileChannel ch = FileChannel.open(file, StandardOpenOption.CREATE, StandardOpenOption.READ, StandardOpenOption.WRITE);
             FileLock ignored = ch.lock()) {
            shared = read(ch);
            if (update) { touch(shared); write(ch, shared); }
        } catch (Exception e) {
            if (ticks % 200 == 0) LOG.warn("UncleCraft pads: can't use {}: {}", file, e.toString());
        }
    }

    private void touch(Properties p) {
        p.setProperty("alive." + me, Long.toString(System.currentTimeMillis()));
        if (myKey != null) p.setProperty("pad." + me, myKey); else p.remove("pad." + me);
        if (keyboard) p.setProperty("kb." + me, "1"); else p.remove("kb." + me);
    }

    private static Properties read(FileChannel ch) throws Exception {
        ByteBuffer b = ByteBuffer.allocate((int) Math.min(ch.size(), 64 * 1024));
        ch.read(b, 0);
        Properties p = new Properties();
        p.load(new StringReader(new String(b.array(), 0, b.position(), StandardCharsets.UTF_8)));
        return p;
    }

    private static void write(FileChannel ch, Properties p) throws Exception {
        StringWriter w = new StringWriter();
        p.store(w, "UncleCraft split-screen: which controller each player took");
        ch.truncate(0);
        ch.write(ByteBuffer.wrap(w.toString().getBytes(StandardCharsets.UTF_8)), 0);
    }
}
