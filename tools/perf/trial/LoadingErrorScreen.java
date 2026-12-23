package net.neoforged.neoforge.client.gui;

public final class LoadingErrorScreen {
    private final java.util.List<String> modLoadErrors;
    public LoadingErrorScreen(boolean warning) {
        modLoadErrors = warning ? java.util.List.of() : java.util.List.of("error");
    }
}
