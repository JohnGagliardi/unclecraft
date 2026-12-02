package unclecraft.tile.pause;

import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.GuiGraphicsExtractor;
import net.minecraft.client.gui.components.Tooltip;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.client.multiplayer.ClientPacketListener;
import net.minecraft.client.multiplayer.PlayerInfo;
import net.minecraft.network.chat.Component;

import java.util.ArrayList;
import java.util.List;

/**
 * Who's online (the tab list: only players on this server, so not the Pokémon server), one button each, in columns.
 * A name closes the menu and runs /goto <name>; the answer shows in chat. Too many to fit: the last button runs
 * /goto, which lists everyone in chat. Back (or Esc) returns to the pause menu.
 */
public final class GoToPlayerScreen extends Screen {
    private static final int W = 120;
    private static final int ROW = 24;
    private static final int GAP = 8;

    private final Screen pause;
    private Component hint = Component.empty();

    public GoToPlayerScreen(Screen pause) {
        super(Component.literal("Go to a player"));
        this.pause = pause;
    }

    @Override
    protected void init() {
        List<String> names = new ArrayList<>();
        ClientPacketListener c = this.minecraft.getConnection();
        if (c != null) {
            String me = c.getLocalGameProfile().name();
            for (PlayerInfo info : c.getListedOnlinePlayers()) {
                String name = info.getProfile().name();
                if (name != null && !name.equals(me)) names.add(name);
            }
        }
        names.sort(String.CASE_INSENSITIVE_ORDER);

        this.hint = Component.literal(names.isEmpty() ? "Nobody else is on right now." : "Pick someone. They're asked first.");

        int top = 54;
        int rows = Math.max(1, (this.height - top - 40) / ROW);
        int cols = Math.max(1, Math.min(4, (this.width - 20) / (W + GAP)));
        int slots = rows * cols;
        int used = Math.min(names.size(), slots);
        int colsUsed = Math.max(1, Math.min(cols, (used + rows - 1) / rows));
        int left = (this.width - (colsUsed * W + (colsUsed - 1) * GAP)) / 2;

        for (int i = 0; i < used; i++) {
            int x = left + (i / rows) * (W + GAP);
            int y = top + (i % rows) * ROW;
            if (i == slots - 1 && names.size() > slots) {
                this.addRenderableWidget(Button.builder(Component.literal("+" + (names.size() - i) + " more..."), (b) -> this.go("goto"))
                    .bounds(x, y, W, 20).tooltip(Tooltip.create(Component.literal("List everyone in chat"))).build());
                break;
            }
            String name = names.get(i);
            this.addRenderableWidget(Button.builder(Component.literal(name), (b) -> this.go("goto " + name))
                .bounds(x, y, W, 20).tooltip(Tooltip.create(Component.literal("Ask " + name + " if you can come to them"))).build());
        }

        this.addRenderableWidget(Button.builder(Component.literal("Back"), (b) -> this.onClose())
            .bounds(this.width / 2 - 100, this.height - 30, 200, 20).build());
    }

    // drawn here: StringWidget in 26.x doesn't keep the x it is given, so it can't be centred
    @Override
    public void extractRenderState(GuiGraphicsExtractor g, int mouseX, int mouseY, float delta) {
        super.extractRenderState(g, mouseX, mouseY, delta);
        g.centeredText(this.font, this.title, this.width / 2, 20, 0xFFFFFFFF);
        g.centeredText(this.font, this.hint, this.width / 2, 34, 0xFFA0A0A0);
    }

    private void go(String command) {
        FamilyServer.closeMenu(this.minecraft);
        FamilyServer.runCommand(this.minecraft, command);
    }

    @Override
    public void onClose() {
        this.minecraft.gui.setScreen(this.pause);
    }
}
