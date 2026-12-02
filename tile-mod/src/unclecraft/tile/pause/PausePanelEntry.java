package unclecraft.tile.pause;

import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;

/**
 * One button in the Family Server panel on the right of the pause menu (Esc). THE HOOK for new pause-menu features.
 *
 * To add a button: write a class implementing this (public, with a public no-argument constructor), and list it in
 * tile-mod/fabric.mod.json under "entrypoints" -> "unclecraft_pause_panel". Nothing else: PausePanel finds every entry
 * there through Fabric Loader the first time the pause menu opens. Keep each feature in its own class(es).
 *
 * The panel only shows on a server (not in single player), and never when the pause menu is hidden (F3+Esc).
 * Everything here runs on the render thread; a throw is caught and logged, and that button is left out.
 */
public interface PausePanelEntry {
    /** Place in the panel: lower is higher up. Taken: Family Server 10, Back to the city 20. F2 name picker 30, F4 who's online 40. */
    default int order() {
        return 100;
    }

    /** The button's text for this pause menu, or null to leave it out this time. Asked each time the menu is built. */
    Component label(Minecraft mc);

    /** Hover text, or null for none. */
    default Component tooltip(Minecraft mc) {
        return null;
    }

    /**
     * The click. {@code pause} is the open pause screen: open your own screen with {@code mc.gui.setScreen(yours)} and
     * go back with {@code mc.gui.setScreen(pause)}; or call {@link FamilyServer#closeMenu} and act in the game, e.g.
     * {@link FamilyServer#runCommand}.
     */
    void press(Minecraft mc, Screen pause);
}
