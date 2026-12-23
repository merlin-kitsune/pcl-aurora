package net.minecraft.client.gui.screens.worldselection;

import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import net.minecraft.client.Minecraft;

public final class CreateWorldScreen {
    private String name;
    public static void openFresh(Minecraft client, Runnable back) {
        if (back != null) client.screen = new CreateWorldScreen();
    }
    public CreateWorldScreen getUiState() { return this; }
    public void setName(String value) { name = value; }
    private void onCreate() throws IOException {
        if (!name.matches("PCL-[0-9a-f]{32}")) throw new IOException();
        if (Files.exists(Path.of("broken-world"))) throw new IOException("Failed to load registries: private-token");
        boolean supported = !Files.exists(Path.of("unknown-dialog"));
        WorldOpenFlows.confirm(() -> {
            try { enter(); } catch (IOException error) { throw new IllegalStateException(error); }
        }, supported);
        if (!supported) new javax.swing.Timer(1800, event -> System.exit(0)).start();
    }
    private void enter() throws IOException {
        var dir = Files.createDirectories(Path.of("saves", name));
        Files.writeString(dir.resolve("level.dat"), "test");
        var client = Minecraft.getInstance();
        client.screen = null;
        client.level = new Object();
        client.player = new Object();
    }
}
