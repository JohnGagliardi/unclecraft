package unclecraft.tile.pause;

import net.minecraft.client.Minecraft;
import net.minecraft.client.multiplayer.ClientPacketListener;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;

/**
 * "Go to a player" (TODO F4): opens {@link GoToPlayerScreen}, the list of who's online. Picking a name runs
 * /goto <name>; the server (gagliardi GoToPlayer) asks that player first and does the teleport. Hidden on servers
 * without /goto.
 */
public final class GoToPlayerButton implements PausePanelEntry {
    @Override
    public int order() {
        return 40;
    }

    @Override
    public Component label(Minecraft mc) {
        ClientPacketListener c = mc.getConnection();
        if (c == null || c.getCommands().getRoot().getChild("goto") == null) return null;
        return Component.literal("Go to a player");
    }

    @Override
    public Component tooltip(Minecraft mc) {
        return Component.literal("Who's online. Pick someone: they're asked first, then you appear next to them.");
    }

    @Override
    public void press(Minecraft mc, Screen pause) {
        mc.gui.setScreen(new GoToPlayerScreen(pause));
    }
}
