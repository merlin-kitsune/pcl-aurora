package net.minecraft.client.gui.screens;

import net.minecraft.network.chat.contents.TranslatableContents;

public final class ConfirmScreen {
    public interface Action { void accept(boolean yes); }
    public static final class Text {
        private final String key;
        public Text(String key) { this.key = key; }
        public TranslatableContents getContents() { return new TranslatableContents(key); }
    }
    private final Text message;
    private final Action callback;
    public ConfirmScreen(Action action, boolean experimental) {
        callback = action;
        message = new Text(experimental ? "selectWorld.warning.experimental.question" : "selectWorld.warning.deprecated.question");
    }
    public Text getTitle() { return new Text("selectWorld.warning.experimental.title"); }
}
