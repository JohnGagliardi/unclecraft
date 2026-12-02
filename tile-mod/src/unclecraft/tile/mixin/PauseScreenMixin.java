package unclecraft.tile.mixin;

import net.minecraft.client.gui.screens.PauseScreen;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.Shadow;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import unclecraft.tile.pause.PausePanel;

/** Adds the Family Server panel (unclecraft.tile.pause.PausePanel) to the pause menu. Failures are logged, never thrown. */
@Mixin(PauseScreen.class)
public abstract class PauseScreenMixin extends Screen {
    protected PauseScreenMixin(Component title) {
        super(title);
    }

    @Shadow public abstract boolean showsPauseMenu();

    @Inject(method = "init", at = @At("TAIL"), require = 0)
    private void unclecraft$addPanel(CallbackInfo ci) {
        try {
            if (!showsPauseMenu()) return;
            PausePanel.addTo(this, this.children(), (b) -> this.addRenderableWidget(b));
        } catch (Throwable e) {
            org.slf4j.LoggerFactory.getLogger("unclecraft_pause").warn("UncleCraft pause panel: could not add it", e);
        }
    }
}
