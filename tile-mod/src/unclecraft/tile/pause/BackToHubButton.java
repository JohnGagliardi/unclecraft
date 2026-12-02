package unclecraft.tile.pause;

import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;

/** "Back to the city": runs /lobby (the city plugin's spawn; leaves a game first through the games manager's hook). */
public final class BackToHubButton implements PausePanelEntry {
    @Override
    public int order() {
        return 20;
    }

    @Override
    public Component label(Minecraft mc) {
        return Component.literal("Back to the city");
    }

    @Override
    public Component tooltip(Minecraft mc) {
        return Component.literal("Takes you to the city spawn. Same as /lobby.");
    }

    @Override
    public void press(Minecraft mc, Screen pause) {
        FamilyServer.closeMenu(mc);
        FamilyServer.runCommand(mc, "lobby");
    }
}
