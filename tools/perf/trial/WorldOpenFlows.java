package net.minecraft.client.gui.screens.worldselection;

import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.ConfirmScreen;

final class WorldOpenFlows {
    static void confirm(Runnable create, boolean experimental) {
        Minecraft.getInstance().screen = new ConfirmScreen(yes -> {
            if (yes) create.run();
        }, experimental);
    }
}
