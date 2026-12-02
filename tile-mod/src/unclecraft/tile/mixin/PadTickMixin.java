package unclecraft.tile.mixin;

import net.minecraft.client.Minecraft;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;
import unclecraft.tile.pads.PadClaim;

/** UncleCraft split-screen controllers: runs PadClaim once per game tick (it does nothing outside split-screen). */
@Mixin(Minecraft.class)
public abstract class PadTickMixin {
    @Inject(method = "tick", at = @At("TAIL"), require = 0)
    private void unclecraft$padTick(CallbackInfo ci) {
        PadClaim.tick();
    }
}
