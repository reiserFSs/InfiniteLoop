package jp.cradle.link;

import android.app.Activity;
import android.app.PendingIntent;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.provider.Settings;
import android.net.VpnService;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.ArrayAdapter;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final int VPN_REQUEST = 10;
    private static final int TERMUX_PERMISSION_REQUEST = 11;
    private static final int TERMUX_STOP_PERMISSION_REQUEST = 12;
    private static final int LOG_FOLDER_REQUEST = 13;
    private static final int EXPORT_LOG_REQUEST = 14;
    private static final int TERMUX_MOD_PERMISSION_REQUEST = 15;
    private static final int TERMUX_UPDATE_PERMISSION_REQUEST = 16;
    private static final String TERMUX_PACKAGE = "com.termux";
    private static final String TERMUX_RUN_PERMISSION = "com.termux.permission.RUN_COMMAND";
    private static final String SETUP_PATH = "/data/data/com.termux/files/home/.local/share/infinite-loop/setup.sh";
    private static final long START_TIMEOUT_MS = 120_000;
    private static final long PROBE_INTERVAL_MS = 2_000;
    private static final int[] SERVICE_PORTS = {27017, 8080, 2335, 18084};
    private static final String[] SERVICE_NAMES = {"MongoDB", "SDK", "Game", "Relay"};
    private static final RegionProfile[] REGIONS = {
        new RegionProfile("EN", "com.kurogame.punishing.grayraven.en"),
        new RegionProfile("JP", "com.herogame.gplay.punishing.grayraven.jp"),
        new RegionProfile("TW", "com.kurogame.punishing.grayraven.tw"),
        new RegionProfile("KR", "com.kurogame.punishing.grayraven.kr"),
        new RegionProfile("CN", "com.kurogame.haru.kuro")
    };
    private boolean updateChecking;
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    // Network I/O for app updates must not queue behind (or hold up) the service probes on `executor`.
    private final ExecutorService updateExecutor = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Runnable probe = this::checkServices;
    private final Runnable updateVpnButton = this::refreshVpnButton;
    private TextView state;
    private TextView errorState;
    private Button start;
    private Button updateRuntime;
    private TextView updateNotice;
    private Button updateApp;
    private String availableTag;
    /** True while the activity is on screen; lets the install receiver decide whether it may open a screen now. */
    static volatile boolean foreground;
    private Button wizard;
    private Button skipSetup;
    private LinearLayout rootLayout;
    private LinearLayout mainControls;
    private Button installShizuku;
    private boolean dependencyBusy;
    private String dependencyStatus = "";
    private TextView wizardHint;
    private SetupFlow.Step wizardStep = SetupFlow.Step.BUSY;
    private int playStep; // 0 idle, 1 waiting for the server, 2 waiting for the relay
    private boolean playSawStart;
    private static final int WIZARD_PERMISSION_REQUEST = 17;
    private int updatePhase;
    private Button vpn;
    private Switch gmToggle;
    private Switch luaToggle;
    private Button applyMods;
    private ModSelection pendingModSelection;
    private boolean collectingClientLog;
    private byte[] inAppLogcat;
    private long updateStartedAt;
    private final Runnable updateProgressPoll = new Runnable() {
        @Override
        public void run() {
            if (updatePhase != 3) return;
            Uri folder = savedLogFolder();
            long seconds = (SystemClock.elapsedRealtime() - updateStartedAt) / 1000;
            String elapsed = String.format(java.util.Locale.US, "%d:%02d", seconds / 60, seconds % 60);
            executor.execute(() -> {
                String step = LogExport.lastLine(getContentResolver(), folder, "update-progress.txt", "");
                String label;
                if ("Installing".equals(step)) {
                    String phase = LogExport.lastLine(getContentResolver(), folder, "install.log.tmp", "phase=");
                    label = getString(R.string.progress_install);
                    if (phase != null) label += " · " + localizedStep(phase.substring(6).replaceAll(" status=.*$", ""));
                } else {
                    label = localizedStep(step);
                }
                String text = getString(R.string.updating_server_step, label, elapsed);
                ui.post(() -> { if (updatePhase == 3) state.setText(text); });
            });
            ui.postDelayed(this, 2000);
        }
    };
    private static final long CLIENT_LOG_TIMEOUT_MS = 60_000;
    private int selectedRegionIndex = 1;
    private Spinner playerSelector;
    private final List<String> playerNames = new ArrayList<>();
    private String playerCurrent = "";
    private boolean playerSynced;
    private boolean playerSyncing;
    private boolean visible;
    private boolean probing;
    private long startDeadline;
    private boolean stopping;
    private int onlineServices = -1;
    private boolean vpnConnected;
    private boolean relayAvailable;
    private final ArrayDeque<String> recentLog = new ArrayDeque<>();
    private Uri logFolder;

    private static final class RegionProfile {
        final String name;
        final String packageName;
        RegionProfile(String name, String packageName) {
            this.name = name;
            this.packageName = packageName;
        }
    }

    @Override
    public void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        if (savedInstanceState != null) {
            selectedRegionIndex = savedInstanceState.getInt("region", 1);
            startDeadline = savedInstanceState.getLong("startDeadline");
            stopping = savedInstanceState.getBoolean("stopping");
            updatePhase = savedInstanceState.getInt("updatePhase");
        } else {
            String[] names = new String[REGIONS.length];
            for (int index = 0; index < REGIONS.length; index++) names[index] = REGIONS[index].name;
            int detected = ClientPackages.detect(names, installedClients());
            if (detected >= 0) selectedRegionIndex = detected;
        }
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(48, 56, 48, 48);
        root.setGravity(Gravity.CENTER_HORIZONTAL);
        rootLayout = root;

        TextView title = text("Infinite Loop", 28);
        root.addView(title);
        wizard = new Button(this);
        wizard.setTextSize(18);
        wizard.setOnClickListener(view -> onWizard());
        root.addView(wizard);
        wizardHint = text("", 14);
        root.addView(wizardHint);
        skipSetup = new Button(this);
        skipSetup.setText(R.string.skip_setup);
        skipSetup.setOnClickListener(view -> {
            getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", true).apply();
            refreshWizard();
        });
        root.addView(skipSetup);
        errorState = text("", 14);
        errorState.setVisibility(View.GONE);
        root.addView(errorState);
        LinearLayout main = new LinearLayout(this);
        main.setOrientation(LinearLayout.VERTICAL);
        main.setGravity(Gravity.CENTER_HORIZONTAL);
        mainControls = main;
        Spinner regionSelector = new Spinner(this);
        String[] labels = new String[REGIONS.length];
        for (int index = 0; index < REGIONS.length; index++) labels[index] = REGIONS[index].name;
        regionSelector.setAdapter(new ArrayAdapter<>(this, android.R.layout.simple_spinner_dropdown_item, labels));
        regionSelector.setSelection(selectedRegionIndex);
        regionSelector.setOnItemSelectedListener(new android.widget.AdapterView.OnItemSelectedListener() {
            @Override public void onItemSelected(android.widget.AdapterView<?> parent, View view, int position, long id) {
                selectedRegionIndex = position;
                if (wizard != null) refreshWizard();
            }
            @Override public void onNothingSelected(android.widget.AdapterView<?> parent) { }
        });
        main.addView(regionSelector);
        playerSelector = new Spinner(this);
        playerSelector.setVisibility(View.GONE);
        playerSelector.setOnItemSelectedListener(new android.widget.AdapterView.OnItemSelectedListener() {
            @Override public void onItemSelected(android.widget.AdapterView<?> parent, View view, int position, long id) {
                if (position < 0 || position >= playerNames.size() || playerNames.get(position).equals(playerCurrent)) return;
                selectPlayer(playerNames.get(position));
            }
            @Override public void onNothingSelected(android.widget.AdapterView<?> parent) { }
        });
        main.addView(playerSelector);
        state = text("Checking…", 16);
        main.addView(state);
        updateNotice = text("", 14);
        updateNotice.setVisibility(View.GONE);
        main.addView(updateNotice);
        updateApp = new Button(this);
        updateApp.setVisibility(View.GONE);
        updateApp.setOnClickListener(view -> installAppUpdate());
        main.addView(updateApp);
        updateRuntime = new Button(this);
        updateRuntime.setVisibility(View.GONE);
        updateRuntime.setOnClickListener(view -> requestRuntimeUpdate());
        main.addView(updateRuntime);
        showAvailableUpdate();

        start = new Button(this);
        start.setText(R.string.start_server);
        start.setEnabled(false);
        start.setOnClickListener(view -> runTermuxStack(onlineServices > 0));
        main.addView(start);

        vpn = new Button(this);
        vpn.setVisibility(View.GONE);
        vpn.setOnClickListener(view -> {
            if (GameProxyVpnService.isConnected()) {
                GameProxyVpnService.disconnect();
            } else {
                prepareVpn();
            }
        });
        main.addView(vpn);

        LinearLayout mods = new LinearLayout(this);
        mods.setOrientation(LinearLayout.VERTICAL);
        mods.setPadding(24, 16, 24, 16);
        android.graphics.drawable.GradientDrawable frame = new android.graphics.drawable.GradientDrawable();
        frame.setStroke(2, 0x66888888);
        frame.setCornerRadius(16);
        mods.setBackground(frame);
        mods.addView(text("MODs", 14));
        SharedPreferences modPreferences = getSharedPreferences("client-mods", MODE_PRIVATE);
        gmToggle = new Switch(this);
        gmToggle.setText(R.string.gm_menu);
        gmToggle.setChecked(modPreferences.getBoolean("gm", true));
        mods.addView(gmToggle);
        luaToggle = new Switch(this);
        luaToggle.setText(R.string.lua_mods);
        luaToggle.setChecked(modPreferences.getBoolean("lua", false));
        mods.addView(luaToggle);
        View.OnClickListener saveModSelection = view -> {
            modPreferences.edit().putBoolean("gm", gmToggle.isChecked()).putBoolean("lua", luaToggle.isChecked()).apply();
            applyMods.setText(R.string.apply_mods);
        };
        gmToggle.setOnClickListener(saveModSelection);
        luaToggle.setOnClickListener(saveModSelection);
        applyMods = new Button(this);
        applyMods.setText(R.string.apply_mods);
        applyMods.setOnClickListener(view -> runTermuxMods(new ModSelection(gmToggle.isChecked(), luaToggle.isChecked())));
        mods.addView(applyMods);
        installShizuku = new Button(this);
        installShizuku.setText(R.string.install_shizuku);
        installShizuku.setOnClickListener(view -> installDependency(Dependencies.Kind.SHIZUKU));
        mods.addView(installShizuku);
        main.addView(mods, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT,
            LinearLayout.LayoutParams.WRAP_CONTENT));
        root.addView(main, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT,
            LinearLayout.LayoutParams.WRAP_CONTENT));

        Button exportLogs = new Button(this);
        exportLogs.setText(R.string.export_logs);
        exportLogs.setOnClickListener(view -> exportLogs());
        root.addView(exportLogs);

        Button diagnostics = new Button(this);
        diagnostics.setText(R.string.diagnostics);
        diagnostics.setOnClickListener(view -> new android.app.AlertDialog.Builder(this)
            .setTitle(R.string.diagnostics).setMessage(diagnosticsText()).setPositiveButton(R.string.ok, null).show());
        root.addView(diagnostics);

        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.addView(root);
        setContentView(scroll);
        refreshWizard();
        if (updatePhase != 0) refreshServerButton();
        handleTermuxResult(getIntent());
    }

    private TextView text(String value, int size) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setPadding(0, 18, 0, 18);
        return view;
    }

    private void checkServices() {
        ui.removeCallbacks(probe);
        if (!visible || probing) return;
        probing = true;
        executor.execute(() -> {
            int online = 0;
            StringBuilder details = new StringBuilder();
            for (int i = 0; i < SERVICE_PORTS.length; i++) {
                boolean up = reachable("127.0.0.1", SERVICE_PORTS[i]);
                if (up) online++;
                if (i > 0) details.append('\n');
                details.append(SERVICE_NAMES[i]).append(": ").append(up ? "Online" : "Offline");
            }
            int count = online;
            boolean relay = reachable("127.0.0.1", 18084);
            ui.post(() -> {
                relayAvailable = relay;
                showProgress(count, details.toString());
            });
        });
    }

    private void showProgress(int online, String details) {
        probing = false;
        if (!visible) return;
        if (onlineServices != online) record("Services: " + online + "/" + SERVICE_PORTS.length + " online");
        onlineServices = online;
        int total = SERVICE_PORTS.length;
        if (online != total) {
            playerSynced = false;
            playerSelector.setVisibility(View.GONE);
        } else if (!playerSynced && !playerSyncing) {
            syncPlayers();
        }
        if (updatePhase == 1) {
            if (online == 0) { dispatchRuntimeUpdate(); return; }
            updatePhase = 2;
            runTermuxStack(true);
            if (startDeadline == 0) finishRuntimeUpdate(false, "Could not stop server");
            return;
        }
        boolean ready = online == total;
        boolean finished = startDeadline != 0 && (stopping ? online == 0 : ready);
        boolean timedOut = startDeadline != 0 && !finished && SystemClock.elapsedRealtime() >= startDeadline;
        if (timedOut) {
            reportError(stopping ? "SERVER_STOP_TIMEOUT" : "SERVER_START_TIMEOUT", details.replace('\n', ';'));
        }
        if (finished || timedOut) startDeadline = 0;
        if (updatePhase == 2 && (finished || timedOut)) {
            if (timedOut) finishRuntimeUpdate(false, "Server stop timed out");
            else dispatchRuntimeUpdate();
            return;
        }
        if (updatePhase == 3) {
            state.setText(R.string.updating_runtime);
            return;
        }
        String label = getString(timedOut ? R.string.timed_out : startDeadline != 0 ? (stopping ? R.string.stopping : R.string.starting)
            : ready ? R.string.running : online == 0 ? R.string.stopped : R.string.services);
        state.setText(getString(R.string.services_online, label, online, total));
        refreshServerButton();
        advancePlay();
        if (startDeadline != 0) ui.postDelayed(probe, PROBE_INTERVAL_MS);
    }

    /** Fills the account list from the running server and switches it to the account chosen earlier. */
    private void syncPlayers() {
        playerSyncing = true;
        updateExecutor.execute(() -> {
            PlayerAccounts.Listing found = null;
            String current = "";
            String failure = null;
            try {
                PlayerAccounts.Listing listing = PlayerAccounts.list();
                found = listing;
                current = listing.current;
            } catch (java.io.IOException error) {
                failure = String.valueOf(error.getMessage());
            }
            PlayerAccounts.Listing shown = found;
            String active = current;
            String problem = failure;
            ui.post(() -> {
                playerSyncing = false;
                playerSynced = true;
                if (problem != null) {
                    record("Accounts unavailable: " + problem);
                } else {
                    playerNames.clear();
                    playerNames.addAll(shown.users);
                    List<String> labels = new ArrayList<>();
                    for (int position = 0; position < shown.users.size(); position++) {
                        labels.add(PlayerAccounts.label(shown, position, getString(R.string.account_label), getString(R.string.account_label_last)));
                    }
                    playerCurrent = active;
                    playerSelector.setAdapter(new ArrayAdapter<>(this, android.R.layout.simple_spinner_dropdown_item, labels));
                    int index = playerNames.indexOf(active);
                    if (index >= 0) playerSelector.setSelection(index);
                    playerSelector.setVisibility(playerNames.size() > 1 ? View.VISIBLE : View.GONE);
                }
                advancePlay();
            });
        });
    }

    private void selectPlayer(String username) {
        playerCurrent = username;
        updateExecutor.execute(() -> {
            try {
                PlayerAccounts.select(username);
                ui.post(() -> record("Account: " + username));
            } catch (java.io.IOException error) {
                ui.post(() -> reportError("ACCOUNT_SELECT", String.valueOf(error.getMessage())));
            }
        });
    }

    private void refreshServerButton() {
        start.setEnabled(startDeadline == 0 && updatePhase == 0);
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        if (onlineServices > 0 && !setup.getBoolean("runtimeInstalled", false)) setup.edit().putBoolean("runtimeInstalled", true).apply();
        boolean runtimeOutdated = setup.getBoolean("runtimeInstalled", false)
            && !currentVersion().equals(setup.getString("runtimeVersion", ""));
        updateRuntime.setText(getString(R.string.update_server, currentVersion()));
        updateRuntime.setVisibility(runtimeOutdated && updatePhase == 0 ? View.VISIBLE : View.GONE);
        updateRuntime.setEnabled(startDeadline == 0 && updatePhase == 0);
        applyMods.setEnabled(updatePhase == 0);
        start.setText(startDeadline != 0 ? (stopping ? R.string.stopping : R.string.starting)
            : onlineServices > 0 ? R.string.stop_server : R.string.start_server);
        refreshWizard();
    }

    private void refreshVpnButton() {
        String failure = GameProxyVpnService.takeError();
        if (failure != null) reportError("RELAY", failure);
        boolean connected = GameProxyVpnService.isConnected();
        if (vpnConnected != connected) record(connected ? "Relay connected" : "Relay stopped");
        vpnConnected = connected;
        vpn.setText(connected ? R.string.stop_relay : R.string.start_relay);
        vpn.setVisibility(connected || relayAvailable ? View.VISIBLE : View.GONE);
        advancePlay();
        if (visible) ui.postDelayed(updateVpnButton, 500);
    }

    private RegionProfile selectedRegion() {
        return REGIONS[selectedRegionIndex];
    }

    private boolean reachable(String host, int port) {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(host, port), 1200);
            return true;
        } catch (Exception ignored) {
            return false;
        }
    }

    /** Every installed PGR client build: any launchable app whose id looks like one, plus each region's canonical id. */
    private List<String> installedClients() {
        List<String> found = new ArrayList<>();
        Intent launcher = new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER);
        for (ResolveInfo info : getPackageManager().queryIntentActivities(launcher, 0)) {
            String name = info.activityInfo.packageName;
            if (ClientPackages.region(name) != null && !found.contains(name)) found.add(name);
        }
        for (String build : ClientPackages.KNOWN_BUILDS) {
            if (!found.contains(build) && installed(build)) found.add(build);
        }
        return found;
    }

    /** The package of the build of this region that is installed (Google Play and store builds differ in id). */
    private String clientPackage(RegionProfile region) {
        return ClientPackages.choose(region.name, installedClients(), region.packageName);
    }

    private String currentVersion() {
        try {
            String version = getPackageManager().getPackageInfo(getPackageName(), 0).versionName;
            return version == null ? "0" : version;
        } catch (PackageManager.NameNotFoundException ignored) {
            return "0";
        }
    }

    /** Shows the update remembered from the last check, if it is still newer than the installed version. */
    private void showAvailableUpdate() {
        String tag = getSharedPreferences("app-update", MODE_PRIVATE).getString("availableTag", null);
        String version = UpdateChecker.versionOfTag(tag);
        String current = currentVersion();
        boolean newer = version != null && UpdateChecker.compare(version, current) > 0;
        availableTag = newer ? tag : null;
        updateNotice.setVisibility(newer ? View.VISIBLE : View.GONE);
        updateApp.setVisibility(newer ? View.VISIBLE : View.GONE);
        updateApp.setEnabled(newer);
        if (newer) {
            updateNotice.setText(getString(R.string.update_available, version, current));
            updateApp.setText(getString(R.string.download_install, version));
        }
    }

    /** Every time the app is opened, asks GitHub Releases whether a newer launcher exists and remembers the answer. */
    private void checkAppUpdate() {
        if (updateChecking) return;
        updateChecking = true;
        SharedPreferences preferences = getSharedPreferences("app-update", MODE_PRIVATE);
        String repository = getString(R.string.update_repository);
        String current = currentVersion();
        updateExecutor.execute(() -> {
            try {
                String tag = AppUpdater.check(repository, current);
                preferences.edit().putString("availableTag", tag).apply();
                ui.post(() -> {
                    updateChecking = false;
                    showAvailableUpdate();
                });
            } catch (Exception exception) {
                ui.post(() -> {
                    updateChecking = false;
                    record("Update check failed: " + exception.getClass().getSimpleName());
                });
            }
        });
    }

    private void installAppUpdate() {
        String tag = availableTag;
        if (tag == null) return;
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install, Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        updateApp.setEnabled(false);
        updateApp.setText(R.string.downloading);
        String repository = getString(R.string.update_repository);
        updateExecutor.execute(() -> {
            try {
                File apk = AppUpdater.download(this, repository, tag);
                PendingIntent result = PendingIntent.getBroadcast(this, 0, new Intent(this, InstallResultReceiver.class),
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
                AppUpdater.install(this, apk, result);
                record("Update " + tag + " handed to the installer");
            } catch (Exception exception) {
                ui.post(() -> reportError("APP_UPDATE", exception.getClass().getSimpleName() + ": " + exception.getMessage()));
            }
            ui.post(this::showAvailableUpdate);
        });
    }

    /** Recomputes the wizard's single next action from what is installed and granted. */
    private void refreshWizard() {
        if (wizard == null) return;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        boolean serverUp = onlineServices > 0;
        SetupFlow.State current = new SetupFlow.State();
        current.termuxInstalled = installed(TERMUX_PACKAGE);
        current.termuxPermission = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
        current.termuxReady = serverUp || setup.getBoolean("termuxReady", false);
        current.bootstrapOpened = setup.getBoolean("bootstrapOpened", false);
        current.runtimeInstalled = serverUp || setup.getBoolean("runtimeInstalled", false);
        current.clientInstalled = installed(clientPackage(selectedRegion()));
        current.busy = updatePhase != 0 || startDeadline != 0;
        current.playing = playStep != 0;
        wizardStep = SetupFlow.next(current);
        boolean fullScreen = SetupFlow.setupPending(current) && !setup.getBoolean("setupSkipped", false);
        if (mainControls != null) {
            mainControls.setVisibility(fullScreen ? View.GONE : View.VISIBLE);
            skipSetup.setVisibility(fullScreen ? View.VISIBLE : View.GONE);
            skipSetup.setEnabled(updatePhase == 0 && !dependencyBusy);
            rootLayout.setGravity(fullScreen ? Gravity.CENTER : Gravity.CENTER_HORIZONTAL);
            wizard.setTextSize(fullScreen ? 22 : 18);
        }
        wizard.setText(wizardStep.labelRes);
        wizard.setEnabled(wizardStep.enabled);
        wizardHint.setText(wizardStep.hintRes);
        if (dependencyBusy) {
            wizardStep = SetupFlow.Step.BUSY;
            wizard.setText(dependencyStatus);
            wizard.setEnabled(false);
            wizardHint.setText(SetupFlow.Step.BUSY.hintRes);
        }
        if (installShizuku != null) {
            boolean missing = !installed(Dependencies.Kind.SHIZUKU.packageName);
            installShizuku.setVisibility(missing ? View.VISIBLE : View.GONE);
            installShizuku.setEnabled(!dependencyBusy);
        }
    }

    /** Downloads Termux or Shizuku and hands it to the system installer, which asks the user to confirm. */
    private void installDependency(Dependencies.Kind kind) {
        if (dependencyBusy) return;
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install, Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        dependencyBusy = true;
        dependencyStatus = getString(R.string.downloading_dep, kind.title);
        refreshWizard();
        updateExecutor.execute(() -> {
            try {
                File apk = AppUpdater.downloadDependency(this, kind, bytes -> ui.post(() -> {
                    dependencyStatus = getString(R.string.downloading_dep_mb, kind.title, bytes >> 20);
                    refreshWizard();
                }));
                PendingIntent result = PendingIntent.getBroadcast(this, 0, new Intent(this, InstallResultReceiver.class),
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
                AppUpdater.install(this, apk, kind.packageName, result);
                record(kind.title + " handed to the installer");
            } catch (Exception exception) {
                ui.post(() -> {
                    reportError("DEPENDENCY", kind.title + ": " + exception.getClass().getSimpleName());
                    Toast.makeText(this, getString(R.string.download_failed, kind.title), Toast.LENGTH_LONG).show();
                    startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(kind.releasesPage())));
                });
            }
            ui.post(() -> {
                dependencyBusy = false;
                refreshWizard();
            });
        });
    }

    private void onWizard() {
        switch (wizardStep) {
            case TERMUX_MISSING:
                installDependency(Dependencies.Kind.TERMUX);
                break;
            case TERMUX_PERMISSION:
                requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, WIZARD_PERMISSION_REQUEST);
                break;
            case TERMUX_BOOTSTRAP: {
                ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
                clipboard.setPrimaryClip(ClipData.newPlainText("Termux command", SetupFlow.BOOTSTRAP_COMMAND));
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("bootstrapOpened", true).apply();
                Toast.makeText(this, R.string.copied_paste, Toast.LENGTH_LONG).show();
                Intent termux = getPackageManager().getLaunchIntentForPackage(TERMUX_PACKAGE);
                if (termux != null) startActivity(termux);
                refreshWizard();
                break;
            }
            case TERMUX_CONFIRM:
            case RUNTIME:
                requestRuntimeUpdate();
                break;
            case PLAY:
            case CANCEL:
                togglePlay();
                break;
            default:
                break;
        }
    }

    /** PLAY: start the server if needed, then the relay, then open the game; tapping again cancels. */
    private void togglePlay() {
        if (playStep != 0) {
            playStep = 0;
            refreshWizard();
            return;
        }
        if (updatePhase != 0 || startDeadline != 0) return;
        if (onlineServices < 0) {
            checkServices();
            return;
        }
        playStep = 1;
        playSawStart = false;
        if (onlineServices != SERVICE_PORTS.length) runTermuxStack(false);
        refreshWizard();
        advancePlay();
    }

    private void advancePlay() {
        if (playStep == 0 || updatePhase != 0) return;
        if (startDeadline != 0) {
            playSawStart = true;
            return;
        }
        if (playStep == 1) {
            if (onlineServices == SERVICE_PORTS.length) {
                if (!playerSynced) return; // the chosen account must be in place before the game signs in
                playStep = 2;
                if (!GameProxyVpnService.isConnected()) {
                    prepareVpn();
                    return;
                }
            } else if (playSawStart) {
                // The start ended without every service online; the error is already on screen.
                playStep = 0;
                refreshWizard();
                return;
            } else {
                return;
            }
        }
        if (playStep == 2 && GameProxyVpnService.isConnected()) {
            playStep = 0;
            launchGame();
            refreshWizard();
        }
    }

    private void launchGame() {
        Intent launch = getPackageManager().getLaunchIntentForPackage(clientPackage(selectedRegion()));
        if (launch == null) {
            reportError("LAUNCH", "Game cannot be opened");
            return;
        }
        record("Launching game");
        startActivity(launch);
    }

    /** Installed but switched off in Android's app settings: Termux then cannot be started or run commands. */
    private boolean packageDisabled(String packageName) {
        try {
            return !getPackageManager().getApplicationInfo(packageName, 0).enabled;
        } catch (PackageManager.NameNotFoundException ignored) {
            return false;
        }
    }

    private boolean installed(String packageName) {
        try {
            getPackageManager().getApplicationInfo(packageName, 0);
            return true;
        } catch (PackageManager.NameNotFoundException ignored) {
            return false;
        }
    }

    private void runTermuxStack(boolean stopRequested) {
        if (startDeadline != 0) return;
        if (packageDisabled(TERMUX_PACKAGE)) {
            reportError("TERMUX_DISABLED", "Termux is disabled");
            return;
        }
        if (!installed(TERMUX_PACKAGE)) {
            reportError("TERMUX_MISSING", "Termux not installed");
            return;
        }
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] { TERMUX_RUN_PERMISSION },
                stopRequested ? TERMUX_STOP_PERMISSION_REQUEST : TERMUX_PERMISSION_REQUEST);
            return;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", new String[] {
            "/data/data/com.termux/files/home/.local/share/infinite-loop/setup.sh",
            stopRequested ? "stop" : "start"
        });
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_LABEL", "Infinite Loop");
        command.putExtra("com.termux.RUN_COMMAND_DESCRIPTION", stopRequested ? "Stops the local server." : "Starts the local server.");
        try {
            if (startForegroundService(command) == null) {
                reportError("TERMUX_SERVICE", "Termux service not found");
                return;
            }
            startDeadline = SystemClock.elapsedRealtime() + START_TIMEOUT_MS;
            stopping = stopRequested;
            record(stopping ? "Server stop requested" : "Server start requested");
            refreshServerButton();
            state.setText(stopping ? R.string.stopping : R.string.starting);
            checkServices();
        } catch (SecurityException exception) {
            reportError("TERMUX_PERMISSION", exception.getClass().getSimpleName());
        } catch (IllegalStateException exception) {
            reportError("TERMUX_START_BLOCKED", exception.getClass().getSimpleName());
        }
    }

    private void requestRuntimeUpdate() {
        if (updatePhase != 0 || startDeadline != 0) return;
        if (packageDisabled(TERMUX_PACKAGE)) {
            reportError("TERMUX_DISABLED", "Termux is disabled");
            return;
        }
        if (!installed(TERMUX_PACKAGE)) {
            reportError("TERMUX_MISSING", "Termux not installed");
            return;
        }
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_UPDATE_PERMISSION_REQUEST);
            return;
        }
        updatePhase = 1;
        state.setText(R.string.checking_server);
        refreshServerButton();
        checkServices();
    }

    private void dispatchRuntimeUpdate() {
        // The runtime ships in the same release as this app, so its tag is derived from the installed version.
        String repository = getString(R.string.update_repository);
        String tag = UpdateChecker.TAG_PREFIX + currentVersion();
        String[] arguments;
        try (InputStream script = getAssets().open("update-runtime.sh")) {
            if (!UpdateChecker.validRepository(repository) || UpdateChecker.versionOfTag(tag) == null) {
                throw new IOException("Invalid update source");
            }
            java.io.ByteArrayOutputStream text = new java.io.ByteArrayOutputStream();
            byte[] buffer = new byte[4096];
            for (int count; (count = script.read(buffer)) > 0; ) text.write(buffer, 0, count);
            arguments = ModSelection.runtimeUpdateArguments(new String(text.toByteArray(), StandardCharsets.UTF_8), repository, tag);
        } catch (IOException exception) {
            updatePhase = 3;
            finishRuntimeUpdate(false, exception.getMessage());
            return;
        }
        updatePhase = 3;
        startDeadline = 0;
        state.setText(getString(R.string.updating_runtime_to, currentVersion()));
        updateStartedAt = SystemClock.elapsedRealtime();
        ui.removeCallbacks(updateProgressPoll);
        ui.postDelayed(updateProgressPoll, 2000);
        refreshServerButton();
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", arguments);
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        Intent result = new Intent(this, MainActivity.class);
        result.setAction("jp.cradle.link.UPDATE_RESULT");
        PendingIntent pending = PendingIntent.getActivity(this, (int) (SystemClock.elapsedRealtime() & 0x7fffffff),
            result, PendingIntent.FLAG_ONE_SHOT | PendingIntent.FLAG_MUTABLE);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", pending);
        try {
            if (startForegroundService(command) == null) finishRuntimeUpdate(false, "Termux service not found");
        } catch (SecurityException | IllegalStateException exception) {
            finishRuntimeUpdate(false, exception.toString());
        }
    }

    private void finishRuntimeUpdate(boolean success, String detail) {
        updatePhase = 0;
        startDeadline = 0;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        if (success) {
            setup.edit().putBoolean("termuxReady", true).putBoolean("runtimeInstalled", true)
                .putString("runtimeVersion", currentVersion()).apply();
        } else if (!setup.getBoolean("termuxReady", false)) {
            // Termux may still refuse commands: send the wizard back to the one-line command.
            setup.edit().putBoolean("bootstrapOpened", false).apply();
        }
        refreshServerButton();
        if (success) {
            errorState.setVisibility(View.GONE);
            state.setText(R.string.runtime_updated);
            record("Runtime update completed");
        } else {
            state.setText(R.string.update_failed);
            reportError("UPDATE_FAILED", detail + " · Export Logs");
        }
        if (ModSelection.restartAfterRuntimeUpdate(success)) runTermuxStack(false);
        else if (success) checkServices();
    }

    private void runTermuxMods(ModSelection selection) {
        if ((selection.gm || selection.lua)
            && (onlineServices != SERVICE_PORTS.length || !GameProxyVpnService.isConnected())) {
            reportError("MOD_SERVER", "Start Server and Relay before applying MODs");
            return;
        }
        RegionProfile region = selectedRegion();
        String gamePackage = clientPackage(region);
        if (!installed(gamePackage)) {
            reportError("MOD_CLIENT", region.name + " client not installed");
            return;
        }
        if (packageDisabled(TERMUX_PACKAGE)) {
            reportError("TERMUX_DISABLED", "Termux is disabled");
            return;
        }
        if (!installed(TERMUX_PACKAGE)) {
            reportError("TERMUX_MISSING", "Termux not installed");
            return;
        }
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            pendingModSelection = selection;
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_MOD_PERMISSION_REQUEST);
            return;
        }

        String[] arguments = selection.setupArguments(SETUP_PATH, gamePackage);
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", arguments);
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop MODs");
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_DESCRIPTION", "Builds and applies the selected client MODs.");
        Intent result = new Intent(this, MainActivity.class);
        result.setAction("jp.cradle.link.MOD_RESULT");
        int requestCode = (int) (SystemClock.elapsedRealtime() & 0x7fffffff);
        PendingIntent pendingResult = PendingIntent.getActivity(
            this,
            requestCode,
            result,
            PendingIntent.FLAG_ONE_SHOT | PendingIntent.FLAG_MUTABLE);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", pendingResult);
        try {
            if (startForegroundService(command) == null) {
                reportError("TERMUX_SERVICE", "Termux service not found");
                return;
            }
            applyMods.setEnabled(false);
            applyMods.setText(selection.gm || selection.lua ? R.string.building : R.string.restoring);
            record("Client MOD command requested");
        } catch (SecurityException exception) {
            applyMods.setEnabled(true);
            applyMods.setText(R.string.apply_mods);
            reportError("TERMUX_PERMISSION", exception.getClass().getSimpleName());
        } catch (IllegalStateException exception) {
            applyMods.setEnabled(true);
            applyMods.setText(R.string.apply_mods);
            reportError("TERMUX_START_BLOCKED", exception.getClass().getSimpleName());
        }
    }

    /** What a Termux command printed, shortened to its end: setup.sh writes its progress and errors to stdout, the rest to stderr. */
    private static String termuxOutput(Bundle result) {
        String output = (result.getString("stdout", "") + "\n" + result.getString("stderr", "")).trim();
        return output.length() > 600 ? output.substring(output.length() - 600) : output;
    }

    private static String lastLines(String text, int count) {
        String[] lines = text.split("\\r?\\n");
        StringBuilder kept = new StringBuilder();
        for (int index = Math.max(0, lines.length - count); index < lines.length; index++) {
            if (kept.length() > 0) kept.append('\n');
            kept.append(lines[index]);
        }
        return kept.toString();
    }

    private void handleTermuxResult(Intent intent) {
        if (intent == null) return;
        if ("jp.cradle.link.UPDATE_RESULT".equals(intent.getAction())) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
            // The script ran, so Termux does accept commands from this app, whatever the script then reported.
            if (result != null && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK && result.getInt("exitCode", -1) >= 0) {
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("termuxReady", true).apply();
            }
            String detail = result == null ? "Termux returned no result" : termuxOutput(result);
            if (detail.isEmpty() && result != null) detail = result.getString("errmsg", "exit " + result.getInt("exitCode", -1));
            finishRuntimeUpdate(success, detail);
            intent.removeExtra("result");
            return;
        }
        if ("jp.cradle.link.CLIENT_LOG_RESULT".equals(intent.getAction())) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
            String detail = "";
            if (!success) {
                String output = result == null ? "" : result.getString("stdout", "");
                if (output.contains("Server is not running")) {
                    detail = "Shizuku is not running; start it and export again";
                } else {
                    detail = result == null ? "no result" : termuxOutput(result);
                    if (detail.isEmpty() && result != null) detail = result.getString("errmsg", "exit " + result.getInt("exitCode", -1));
                    if (detail.length() > 300) detail = detail.substring(detail.length() - 300);
                }
            }
            if (collectingClientLog) finishClientLog(success ? "Client log collected" : "Client log failed: " + detail.replace("\n", " "));
            intent.removeExtra("result");
            return;
        }
        if (!"jp.cradle.link.MOD_RESULT".equals(intent.getAction())) return;
        intent.setAction(null);
        applyMods.setEnabled(true);
        Bundle result = intent.getBundleExtra("result");
        if (result == null) return;
        int exitCode = result.getInt("exitCode", -1);
        int errorCode = result.getInt("err", Activity.RESULT_OK);
        String stderr = lastLines(termuxOutput(result), 3);
        String errorMessage = result.getString("errmsg", "").trim();
        if (exitCode == 0 && errorCode == Activity.RESULT_OK) {
            errorState.setVisibility(View.GONE);
            applyMods.setText(R.string.applied_restart);
            record("Client MOD command completed");
        } else {
            applyMods.setText(R.string.apply_mods);
            String detail = !stderr.isEmpty() ? stderr : (!errorMessage.isEmpty() ? errorMessage : "exit " + exitCode);
            int newline = detail.lastIndexOf('\n');
            reportError("MOD_APPLY", newline >= 0 ? detail.substring(newline + 1) : detail);
        }
        intent.removeExtra("result");
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        handleTermuxResult(intent);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == WIZARD_PERMISSION_REQUEST) {
            refreshWizard();
            return;
        }
        if ((requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) && grantResults.length == 1
            && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            runTermuxStack(requestCode == TERMUX_STOP_PERMISSION_REQUEST);
        } else if (requestCode == TERMUX_UPDATE_PERMISSION_REQUEST && grantResults.length == 1
            && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            requestRuntimeUpdate();
        } else if (requestCode == TERMUX_UPDATE_PERMISSION_REQUEST) {
            reportError("TERMUX_PERMISSION", "Permission not granted");
        } else if (requestCode == TERMUX_MOD_PERMISSION_REQUEST && grantResults.length == 1
            && grantResults[0] == PackageManager.PERMISSION_GRANTED && pendingModSelection != null) {
            ModSelection selection = pendingModSelection;
            pendingModSelection = null;
            runTermuxMods(selection);
        } else if (requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) {
            reportError("TERMUX_PERMISSION", "Permission not granted");
        } else if (requestCode == TERMUX_MOD_PERMISSION_REQUEST) {
            pendingModSelection = null;
            reportError("TERMUX_PERMISSION", "Permission not granted");
        }
    }

    private void prepareVpn() {
        RegionProfile region = selectedRegion();
        if (!installed(clientPackage(region))) {
            Toast.makeText(this, getString(R.string.client_not_found, region.name), Toast.LENGTH_SHORT).show();
            playStep = 0;
            refreshWizard();
            return;
        }
        Intent prepare = VpnService.prepare(this);
        if (prepare != null) {
            startActivityForResult(prepare, VPN_REQUEST);
        } else {
            startRelayVpn();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == VPN_REQUEST && resultCode == RESULT_OK) {
            startRelayVpn();
        } else if (requestCode == VPN_REQUEST) {
            record("Relay permission not granted");
            playStep = 0;
            refreshWizard();
        } else if (requestCode == LOG_FOLDER_REQUEST) {
            logFolder = resultCode == RESULT_OK && data != null ? data.getData() : null;
            if (logFolder != null) {
                try {
                    getContentResolver().takePersistableUriPermission(logFolder, Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    getPreferences(MODE_PRIVATE).edit().putString("serverLogFolder", logFolder.toString()).apply();
                } catch (SecurityException ignored) { }
            }
            chooseLogDestination();
        } else if (requestCode == EXPORT_LOG_REQUEST && resultCode == RESULT_OK && data != null && data.getData() != null) {
            Uri destination = data.getData();
            Uri folder = logFolder;
            byte[] logcat = inAppLogcat;
            String entries = diagnosticsText() + "\n" + String.join("\n", recentLog);
            executor.execute(() -> {
                String result = LogExport.write(getContentResolver(), destination, folder, entries, logcat);
                if ("App log exported".equals(result)) getPreferences(MODE_PRIVATE).edit().remove("serverLogFolder").apply();
                ui.post(() -> Toast.makeText(this, localizedExportResult(result), Toast.LENGTH_SHORT).show());
            });
        }
    }

    private Uri savedLogFolder() {
        String saved = getPreferences(MODE_PRIVATE).getString("serverLogFolder", null);
        return saved == null ? null : Uri.parse(saved);
    }

    private String diagnosticsText() {
        String gamePackage = clientPackage(selectedRegion());
        StringBuilder text = new StringBuilder();
        text.append("App ").append(currentVersion()).append(", server installed ")
            .append(getSharedPreferences("setup", MODE_PRIVATE).getString("runtimeVersion", "unknown"));
        text.append("\nTermux: ").append(packageDisabled(TERMUX_PACKAGE) ? "disabled" : installed(TERMUX_PACKAGE) ? "installed" : "missing")
            .append(", run permission ").append(checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED ? "granted" : "not granted");
        text.append("\nShizuku: ").append(installed(Dependencies.Kind.SHIZUKU.packageName) ? "installed" : "missing");
        text.append("\nREAD_LOGS (in-app client log): ")
            .append(checkSelfPermission("android.permission.READ_LOGS") == PackageManager.PERMISSION_GRANTED ? "granted" : "not granted");
        text.append("\nGame ").append(gamePackage).append(": ").append(installed(gamePackage) ? "installed" : "missing");
        text.append("\nLog folder: ").append(savedLogFolder() == null ? "not selected" : "selected");
        text.append("\nServices online: ").append(onlineServices < 0 ? "unknown" : onlineServices + "/" + SERVICE_PORTS.length);
        return text.toString();
    }

    private String localizedExportResult(String result) {
        switch (result) {
            case "Logs exported": return getString(R.string.log_exported);
            case "App log exported": return getString(R.string.app_log_exported);
            default: return getString(R.string.log_export_failed);
        }
    }

    /** A step name from the install scripts in the user's language; unknown names are shown as they are. */
    private String localizedStep(String step) {
        String amount = ProgressSteps.downloadAmount(step);
        if (amount != null) return getString(R.string.progress_download, amount);
        int id = ProgressSteps.stringFor(step);
        return id == 0 ? step : getString(id);
    }

    private void record(String event) {
        if (recentLog.size() >= 100) recentLog.removeFirst();
        recentLog.addLast(new java.util.Date() + "  " + event);
    }

    private void reportError(String code, String detail) {
        // The tool's output can be pages long: keep its end, where the cause is.
        String shortDetail = detail != null && detail.length() > 400 ? "…" + detail.substring(detail.length() - 400) : detail;
        String message = code + " · " + shortDetail;
        record("ERROR " + code + " · " + detail);
        int hint = ErrorHints.messageFor(code, detail);
        // What to do first, in the user's language; the code and the tool's own words stay below for whoever reads the logs.
        errorState.setText(hint == 0 ? message : getString(hint, ErrorHints.phase(detail)) + "\n(" + message + ")");
        errorState.setVisibility(View.VISIBLE);
    }

    private final Runnable clientLogTimeout = () -> finishClientLog("Client log timed out");

    /** Collects the game's logcat through Termux and Shizuku first, then asks where to save everything. */
    private void exportLogs() {
        if (collectingClientLog) return;
        String gamePackage = clientPackage(selectedRegion());
        inAppLogcat = null;
        if (checkSelfPermission("android.permission.READ_LOGS") == PackageManager.PERMISSION_GRANTED) {
            collectingClientLog = true;
            Toast.makeText(this, R.string.collecting_log, Toast.LENGTH_SHORT).show();
            executor.execute(() -> {
                byte[] collected = null;
                try {
                    Process process = new ProcessBuilder("logcat", "-d", "-v", "threadtime", "-t", "20000").redirectErrorStream(true).start();
                    try (java.io.InputStream in = process.getInputStream()) {
                        collected = LogExport.filterLogcat(new String(LogExport.tail(in, LogExport.MAX_BYTES * 2), java.nio.charset.StandardCharsets.UTF_8), gamePackage);
                    }
                    process.destroy();
                } catch (Exception exception) {
                    collected = null;
                }
                byte[] result = collected;
                ui.post(() -> {
                    inAppLogcat = result;
                    finishClientLog(result == null ? "Client log failed: logcat could not be read" : "Client log collected");
                });
            });
            return;
        }
        if (!installed(TERMUX_PACKAGE) || !installed(gamePackage) || !installed(Dependencies.Kind.SHIZUKU.packageName)
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            record("Client log skipped: needs Shizuku or the READ_LOGS permission");
            chooseLogExport();
            return;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", ModSelection.clientLogArguments(SETUP_PATH, gamePackage));
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop client log");
        Intent result = new Intent(this, MainActivity.class);
        result.setAction("jp.cradle.link.CLIENT_LOG_RESULT");
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", PendingIntent.getActivity(this,
            (int) (SystemClock.elapsedRealtime() & 0x7fffffff), result, PendingIntent.FLAG_ONE_SHOT | PendingIntent.FLAG_MUTABLE));
        try {
            if (startForegroundService(command) == null) {
                finishClientLog("Client log skipped: Termux service not found");
                return;
            }
            collectingClientLog = true;
            Toast.makeText(this, R.string.collecting_log, Toast.LENGTH_SHORT).show();
            ui.postDelayed(clientLogTimeout, CLIENT_LOG_TIMEOUT_MS);
        } catch (SecurityException | IllegalStateException exception) {
            finishClientLog("Client log skipped: " + exception.getClass().getSimpleName());
        }
    }

    private void finishClientLog(String event) {
        ui.removeCallbacks(clientLogTimeout);
        collectingClientLog = false;
        record(event);
        chooseLogExport();
    }

    private void chooseLogExport() {
        String savedFolder = getPreferences(MODE_PRIVATE).getString("serverLogFolder", null);
        logFolder = savedFolder == null ? null : Uri.parse(savedFolder);
        if (logFolder == null) {
            Toast.makeText(this, R.string.select_log_folder, Toast.LENGTH_LONG).show();
            Intent choose = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
            choose.putExtra(Intent.EXTRA_LOCAL_ONLY, true);
            choose.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            startActivityForResult(choose, LOG_FOLDER_REQUEST);
        } else {
            chooseLogDestination();
        }
    }

    private void chooseLogDestination() {
        Intent save = new Intent(Intent.ACTION_CREATE_DOCUMENT);
        save.addCategory(Intent.CATEGORY_OPENABLE);
        save.setType("text/plain");
        save.putExtra(Intent.EXTRA_LOCAL_ONLY, true);
        save.putExtra(Intent.EXTRA_TITLE, "infinite-loop-log.txt");
        startActivityForResult(save, EXPORT_LOG_REQUEST);
    }

    private void startRelayVpn() {
        try {
            startForegroundService(new Intent(this, GameProxyVpnService.class).putExtra("gamePackage", clientPackage(selectedRegion())));
            record("Relay start requested");
        } catch (RuntimeException exception) {
            reportError("RELAY_DISPATCH", exception.getClass().getSimpleName());
        }
    }

    @Override
    protected void onStart() {
        super.onStart();
        visible = true;
        foreground = true;
        Intent waiting = InstallResultReceiver.takePending();
        if (waiting != null) startActivity(waiting);
        refreshVpnButton();
        refreshWizard();
        checkServices();
        checkAppUpdate();
    }

    @Override
    protected void onStop() {
        visible = false;
        foreground = false;
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        super.onStop();
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        outState.putInt("region", selectedRegionIndex);
        outState.putLong("startDeadline", startDeadline);
        outState.putBoolean("stopping", stopping);
        outState.putInt("updatePhase", updatePhase);
        super.onSaveInstanceState(outState);
    }

    @Override
    protected void onDestroy() {
        executor.shutdownNow();
        updateExecutor.shutdownNow();
        super.onDestroy();
    }
}
