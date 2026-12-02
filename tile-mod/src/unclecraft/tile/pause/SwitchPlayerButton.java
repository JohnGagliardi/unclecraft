package unclecraft.tile.pause;

import java.nio.file.Files;
import java.nio.file.Path;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;

/**
 * F2 "Switch player": quits this game so someone else can pick their name for this screen. The app starts the game with
 * -Dunclecraft.switchFile=<path>; the button writes that file and quits, and the app (AppCore.Watch) sees it when the
 * game has closed and opens its name picker for this screen. Hidden when the app didn't pass the property (older app).
 */
public final class SwitchPlayerButton implements PausePanelEntry {
    private static final String FILE = System.getProperty("unclecraft.switchFile");

    @Override
    public int order() {
        return 30;
    }

    @Override
    public Component label(Minecraft mc) {
        return FILE == null || FILE.isBlank() ? null : Component.literal("Switch player");
    }

    @Override
    public Component tooltip(Minecraft mc) {
        return Component.literal("Closes this game. Then pick who plays on this screen in the UncleCraft window.");
    }

    @Override
    public void press(Minecraft mc, Screen pause) {
        try {
            Files.writeString(Path.of(FILE), "switch");
        } catch (Exception e) {
            return; // without the file the app wouldn't reopen the picker: keep playing
        }
        mc.stop(); // like Quit Game: leaves the server and closes the window
    }
}
