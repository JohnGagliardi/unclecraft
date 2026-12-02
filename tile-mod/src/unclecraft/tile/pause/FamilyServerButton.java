package unclecraft.tile.pause;

import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;

/** "Family Server": opens the hub's quick menu, the same one console players get by crouching three times. */
public final class FamilyServerButton implements PausePanelEntry {
    @Override
    public int order() {
        return 10;
    }

    @Override
    public Component label(Minecraft mc) {
        return Component.literal("Family Server");
    }

    @Override
    public Component tooltip(Minecraft mc) {
        return Component.literal("The quick menu: worlds, games, today's news. (Same as crouching three times.)");
    }

    @Override
    public void press(Minecraft mc, Screen pause) {
        FamilyServer.closeMenu(mc);
        FamilyServer.openHubMenu(mc);
    }
}
