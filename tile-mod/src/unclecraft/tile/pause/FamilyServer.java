package unclecraft.tile.pause;

import net.minecraft.client.Minecraft;
import net.minecraft.client.multiplayer.ClientPacketListener;
import net.minecraft.client.player.LocalPlayer;
import net.minecraft.network.protocol.game.ServerboundPlayerInputPacket;
import net.minecraft.world.entity.player.Input;

/** Small helpers for pause-panel buttons that act on the Family Server. Client side only, no server work needed. */
public final class FamilyServer {
    private FamilyServer() {
    }

    /** True when playing on a server (UncleCraft only ever connects to the Family Server), not single player. */
    public static boolean connected(Minecraft mc) {
        return mc.player != null && mc.getConnection() != null && !mc.isLocalServer();
    }

    /** Closes the pause menu and gives the mouse back to the game, like "Back to Game". */
    public static void closeMenu(Minecraft mc) {
        mc.gui.setScreen(null);
        mc.mouseHandler.grabMouse();
    }

    /** Runs a server command as if typed, without the slash: runCommand(mc, "lobby"). */
    public static void runCommand(Minecraft mc, String command) {
        ClientPacketListener c = mc.getConnection();
        if (c != null) c.sendCommand(command);
    }

    /**
     * Opens the hub's quick menu (gagliardi LobbyShortcut: "Back to the city", "Go to a world", "Games", "Today",
     * "What's new", voice...), which the server opens after five crouch changes within 2.5 s. This sends those five
     * changes, then one more back to the player's real crouch state; the server ignores that one (menu cooldown), and
     * the client's own next input packet agrees with it. Bedrock/console players open the same menu by crouching.
     */
    public static void openHubMenu(Minecraft mc) {
        LocalPlayer p = mc.player;
        ClientPacketListener c = mc.getConnection();
        if (p == null || c == null) return;
        Input real = p.getLastSentInput();
        boolean shift = real.shift();
        for (int i = 0; i < 5; i++) {
            shift = !shift;
            c.send(new ServerboundPlayerInputPacket(new Input(real.forward(), real.backward(), real.left(), real.right(),
                real.jump(), shift, real.sprint())));
        }
        c.send(new ServerboundPlayerInputPacket(real));
    }
}
