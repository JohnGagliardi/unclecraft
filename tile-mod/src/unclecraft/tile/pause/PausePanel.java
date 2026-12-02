package unclecraft.tile.pause;

import net.fabricmc.loader.api.FabricLoader;
import net.fabricmc.loader.api.entrypoint.EntrypointContainer;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.components.AbstractWidget;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.components.Tooltip;
import net.minecraft.client.gui.components.events.GuiEventListener;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;
import java.util.function.Consumer;

/**
 * The Family Server panel: a column of buttons to the right of the vanilla pause menu, one per {@link PausePanelEntry}
 * listed under the "unclecraft_pause_panel" entrypoint in fabric.mod.json. PauseScreenMixin calls {@link #addTo} at the
 * end of PauseScreen.init(), which runs again on every resize, so the layout is recomputed each time.
 */
public final class PausePanel {
    public static final String ENTRYPOINT = "unclecraft_pause_panel";
    static final Logger LOG = LoggerFactory.getLogger("unclecraft_pause");
    private static final int GAP = 8, MAX_W = 120, MIN_W = 80, ROW = 24;
    private static List<PausePanelEntry> entries;

    private PausePanel() {
    }

    /** Every entry, in panel order. Loaded once; an entry that fails to load is logged and skipped. */
    static synchronized List<PausePanelEntry> entries() {
        if (entries != null) return entries;
        List<PausePanelEntry> list = new ArrayList<>();
        for (EntrypointContainer<PausePanelEntry> c : FabricLoader.getInstance().getEntrypointContainers(ENTRYPOINT, PausePanelEntry.class)) {
            try {
                list.add(c.getEntrypoint());
            } catch (Throwable e) {
                LOG.warn("UncleCraft pause panel: skipping an entry from {}", c.getProvider().getMetadata().getId(), e);
            }
        }
        list.sort(Comparator.comparingInt(PausePanelEntry::order));
        entries = list;
        LOG.info("UncleCraft pause panel: {} button(s)", list.size());
        return entries;
    }

    /** Adds the panel's buttons to the pause screen; {@code existing} is its widgets so far, {@code add} adds one. */
    public static void addTo(Screen pause, List<? extends GuiEventListener> existing, Consumer<Button> add) {
        Minecraft mc = Minecraft.getInstance();
        if (!FamilyServer.connected(mc)) return;

        List<Button> buttons = new ArrayList<>();
        for (PausePanelEntry e : entries()) {
            try {
                Component label = e.label(mc);
                if (label == null) continue;
                Button.Builder b = Button.builder(label, (btn) -> {
                    try {
                        e.press(mc, pause);
                    } catch (Throwable t) {
                        LOG.warn("UncleCraft pause panel: {} failed", e.getClass().getName(), t);
                    }
                });
                Component tip = e.tooltip(mc);
                if (tip != null) b.tooltip(Tooltip.create(tip));
                buttons.add(b.build());
            } catch (Throwable t) {
                LOG.warn("UncleCraft pause panel: leaving out {}", e.getClass().getName(), t);
            }
        }
        if (buttons.isEmpty()) return;

        // place it beside the vanilla menu: right of it if there's room, else left of it, else the right edge
        int left = Integer.MAX_VALUE, right = 0, top = Integer.MAX_VALUE;
        for (GuiEventListener l : existing) {
            if (!(l instanceof AbstractWidget w) || !w.visible) continue;
            left = Math.min(left, w.getX());
            right = Math.max(right, w.getX() + w.getWidth());
            top = Math.min(top, w.getY());
        }
        if (top == Integer.MAX_VALUE) { left = pause.width / 2 - 102; right = pause.width / 2 + 102; top = pause.height / 4; }
        int x, w;
        int roomRight = pause.width - right - 2 * GAP, roomLeft = left - 2 * GAP;
        if (roomRight >= MIN_W) { w = Math.min(MAX_W, roomRight); x = right + GAP; }
        else if (roomLeft >= MIN_W) { w = Math.min(MAX_W, roomLeft); x = left - GAP - w; }
        else { w = MIN_W; x = pause.width - GAP - w; }
        int y = top;
        for (Button b : buttons) {
            b.setRectangle(w, Button.DEFAULT_HEIGHT, x, y);
            add.accept(b);
            y += ROW;
        }
    }
}
