package net.minecraft.client;

import java.util.concurrent.Executor;
import javax.swing.SwingUtilities;
import net.minecraft.client.gui.screens.TitleScreen;

// 仅在隔离样本的类路径中提供测试组件所需的最小客户端接口。
public final class Minecraft implements Executor {
    private static final Minecraft INSTANCE = new Minecraft();
    public Object level, player, screen = new TitleScreen.CustomTitle();

    public static Minecraft getInstance() { return INSTANCE; }
    public Object getOverlay() { return null; }
    public Object getSingleplayerServer() { return level; }
    public void execute(Runnable action) { SwingUtilities.invokeLater(action); }
}
