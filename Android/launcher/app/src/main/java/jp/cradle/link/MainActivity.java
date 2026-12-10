package jp.cradle.link;

import android.app.Activity;
import android.app.DownloadManager;
import android.app.Dialog;
import android.app.PendingIntent;
import android.content.ActivityNotFoundException;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.net.Uri;
import android.net.VpnService;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.Settings;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.view.Window;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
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
import java.util.Date;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import jp.cradle.link.RuntimeUpdate.Phase;

public final class MainActivity extends Activity {
    private enum Screen { MAIN, SETTINGS, ACCOUNT, REGION, DISPLAY, LANGUAGE, MOD, DIAG, EXPORT, UNINSTALL }

    private static final int VPN_REQUEST = 10;
    private static final int TERMUX_PERMISSION_REQUEST = 11;
    private static final int TERMUX_STOP_PERMISSION_REQUEST = 12;
    private static final int LOG_FOLDER_REQUEST = 13;
    private static final int PROGRESS_FOLDER_REQUEST = 14;
    private static final int TERMUX_MOD_PERMISSION_REQUEST = 15;
    private static final int TERMUX_UPDATE_PERMISSION_REQUEST = 16;
    private static final int WIZARD_PERMISSION_REQUEST = 17;
    private static final String TERMUX_PACKAGE = TermuxCommands.PACKAGE;
    private static final String TERMUX_RUN_PERMISSION = TermuxCommands.PERMISSION;
    private static final String SETUP_PATH = "/data/data/com.termux/files/home/.local/share/infinite-loop/setup.sh";
    private static final String UNINSTALL_ACTION = "jp.cradle.link.UNINSTALL_RESULT";
    private static final String SHIZUKU_ACTION = "jp.cradle.link.SHIZUKU_RESULT";
    private static final String RUNTIME_STATE_ACTION = "jp.cradle.link.RUNTIME_STATE";
    private static final String STACK_START_ACTION = "jp.cradle.link.STACK_START_RESULT";
    private static final String ACCOUNT_CREATE_ACTION = "jp.cradle.link.ACCOUNT_CREATE";
    private static final String UPDATE_STATUS_ACTION = "jp.cradle.link.UPDATE_STATUS";
    private static final String UPDATE_ACTION = "jp.cradle.link.UPDATE_RESULT";
    private static final String STATUS_ACTION = "jp.cradle.link.TERMUX_STATUS";
    private static final long SHIZUKU_CHECK_TIMEOUT_MS = 30_000;
    private static final long START_TIMEOUT_MS = 120_000;
    private static final long PROBE_INTERVAL_MS = 2_000;
    private static final long IDLE_PROBE_INTERVAL_MS = 15_000;
    private static final long UPDATE_CHECK_INTERVAL_MS = 15 * 60_000;
    private static final long CLIENT_LOG_TIMEOUT_MS = 60_000;
    private static final long ACCOUNT_CREATE_TIMEOUT_MS = 60_000;
    private static final ExecutorService ACCOUNT_EXECUTOR = Executors.newSingleThreadExecutor();
    private static final int[] SERVICE_PORTS = {27017, 8080, 2335, 18084};
    private static final String[] CHAIN_NAMES = {"MongoDB", "AscNet", "Relay"};
    private static final String[] LANGUAGE_TAGS = {"", "ja", "en", "ko", "zh-CN", "zh-TW"};
    private static final String[] LANGUAGE_NAMES = {null, "日本語", "English", "한국어", "简体中文", "繁體中文"};
    private static final RegionProfile[] REGIONS = {
        new RegionProfile("EN", "com.kurogame.punishing.grayraven.en"),
        new RegionProfile("JP", "com.herogame.gplay.punishing.grayraven.jp"),
        new RegionProfile("TW", "com.kurogame.punishing.grayraven.tw"),
        new RegionProfile("KR", "com.kurogame.punishing.grayraven.kr"),
        new RegionProfile("CN", "com.kurogame.haru.kuro")
    };

    static volatile boolean foreground;

    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final ExecutorService updateExecutor = Executors.newSingleThreadExecutor();
    private final ExecutorService accountExecutor = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private boolean destroyed;
    private final Runnable probe = this::checkServices;
    private final Runnable updateVpnButton = this::refreshVpnButton;
    private final ArrayDeque<String> recentLog = new ArrayDeque<>();
    private final ArrayDeque<Screen> backStack = new ArrayDeque<>();
    private final List<String> playerNames = new ArrayList<>();
    private final List<String> playerLabels = new ArrayList<>();

    private Palette pal;
    private Widgets w;
    private FrameLayout host;
    private ScrollView scroll;
    private LinearLayout content;
    private UiKit.Progress appProgress;
    private UiKit.Progress dependencyProgress;
    private Button dependencyButton;
    private UiKit.Chain runtimeChain;
    private TextView runtimeDetail;
    private TextView runtimePercent;
    private LinearLayout runtimePhases;
    private Screen screen = Screen.MAIN;
    private Screen renderedScreen;

    private boolean updateChecking;
    private static long lastUpdateCheckAt;
    private boolean updateCheckFailed;
    private boolean updateChecked;
    private boolean appUpdating;
    private String availableTag;
    private boolean dependencyBusy;
    private boolean termuxStatusReady;
    private boolean runtimeStatusInstalled;
    private String dependencyStatus = "";
    private SetupFlow.Step wizardStep = SetupFlow.Step.BUSY;
    private SetupFlow.Step wizardBase = SetupFlow.Step.BUSY;
    private boolean fullScreenWizard;
    private boolean setupFailed;
    private boolean setupFinished;
    private boolean noClientDismissed;
    private int playStep;
    private long vpnStartDeadline;
    private boolean playSawStart;
    private RuntimeUpdate runtimeUpdate;
    private boolean serverUpdateChecking;
    private boolean runtimeMetadataChecking;
    private UpdateChecker.ServerBuild selectedServerBuild;
    private Phase updatePhase = Phase.IDLE;
    private String updateDetail = "";
    private int installPhase = -1;
    private float updateFraction = -1f;
    private boolean progressFolderAsked;
    private int updateStage = -1;
    private float updateInStage = -1f;
    private float appFraction = -1f;
    private float dependencyFraction = -1f;
    private long updateStartedAt;
    private long updateStatusProbeAt;
    private int selectedRegionIndex = 1;
    private String playerCurrent = "";
    private boolean playerSynced;
    private boolean playerSyncing;
    private boolean accountChanging;
    private boolean accountDeleting;
    private boolean maintenanceRequested;
    private String maintenanceDelete;
    private long maintenanceDeadline;
    private boolean restartStackAfterStop;
    private RuntimeState runtimeState = RuntimeState.read("");
    private long runtimeProbeAt = -1;
    private boolean visible;
    private boolean probing;
    private long lastServiceCheckAt;
    private long startDeadline;
    private boolean stopping;
    private boolean stoppingRemote;
    private boolean lastTimedOut;
    private int onlineServices = -1;
    private final boolean[] serviceUp = new boolean[SERVICE_PORTS.length];
    private long runningSince;
    private boolean vpnConnected;
    private String errorText;
    private String notice;
    private ModSelection pendingModSelection;
    private boolean modBusy;
    /** Whether Shizuku's service answers rish: null until checked. */
    private Boolean shizukuRunning;
    private boolean shizukuUnauthorized;
    private boolean shizukuChecking;
    private long shizukuCheckedAt;
    private long shizukuOperationId;
    private boolean shizukuPrompt;
    private boolean shizukuRecheck;
    private boolean termuxPermissionRequested;
    private boolean modRestoring;
    private int modLabelRes = R.string.apply_mods;
    private boolean collectingClientLog;
    private byte[] inAppLogcat;
    private boolean freshClientLog;
    private String clientLogCaptureName;
    private String exportCaptureCache;
    private boolean restoringExportCapture;
    private boolean exportAfterRestore;
    private Uri logFolder;
    private int exportPhase;
    private int exportStep;
    private LogZip.Result exportResult;
    private long[] exportSizes;
    private boolean unModDone;
    private boolean unDataDone;
    private boolean unFilesDone;
    private int unBusy;

    private final Runnable updateProgressPoll = new Runnable() {
        @Override
        public void run() {
            if (destroyed || updatePhase != Phase.INSTALLING) return;
            long expires = runtimeUpdate.expires();
            if (expires <= System.currentTimeMillis()) {
                finishRuntimeUpdate(false, "Runtime update timed out");
                return;
            }
            long now = SystemClock.elapsedRealtime();
            if (updateStatusProbeAt == 0 || now - updateStatusProbeAt >= 5_000) {
                updateStatusProbeAt = now;
                queryUpdateStatus();
            }
            Uri folder = savedLogFolder();
            long seconds = (SystemClock.elapsedRealtime() - updateStartedAt) / 1000;
            String elapsed = String.format(Locale.US, "%d:%02d", seconds / 60, seconds % 60);
            executeIfActive(executor, () -> {
                String step = LogExport.lastLine(getContentResolver(), folder, "update-progress.txt", "");
                String label;
                int index = -1;
                if ("Installing".equals(step)) {
                    // apt and pip print far more than 16 KB between two phases, so look further back for the last one.
                    List<String> phases = LogExport.lines(getContentResolver(), folder, "install.log.tmp", "phase=", 262144);
                    label = getString(R.string.progress_install);
                    if (!phases.isEmpty()) {
                        label += " · " + localizedStep(ProgressSteps.phaseName(phases.get(phases.size() - 1)));
                        index = ProgressSteps.furthestInstallPhase(phases);
                    }
                } else {
                    label = localizedStep(step);
                }
                String text = getString(R.string.updating_server_step, label, elapsed);
                int phaseIndex = index;
                postIfActive(() -> {
                    if (updatePhase != Phase.INSTALLING) return;
                    updateDetail = text;
                    // Progress never goes backwards: an empty or buried line in the logs keeps what was shown.
                    installPhase = ProgressSteps.advance(installPhase, phaseIndex);
                    updateFraction = ProgressSteps.advance(updateFraction, ProgressSteps.fraction(step, installPhase));
                    int stage = ProgressSteps.stage(step);
                    if (stage >= updateStage) {
                        float inStage = ProgressSteps.inStage(step, installPhase);
                        updateInStage = stage == updateStage && inStage < 0 ? updateInStage : inStage;
                        updateStage = stage;
                    }
                    updateRuntimeProgress();
                });
            });
            ui.postDelayed(this, 2000);
        }
    };

    private final Runnable accountCreateTimeout = () -> {
        finishAccountCreate();
        playerSynced = false;
        reportError("ACCOUNT_ADD", "Account creation result timed out");
        if (runtimeState.mode == RuntimeState.Mode.LOCAL) syncPlayers();
    };

    private final Runnable clientLogTimeout = () -> finishClientLog("Client log timed out");

    private static final class RegionProfile {
        final String name;
        final String packageName;

        RegionProfile(String name, String packageName) {
            this.name = name;
            this.packageName = packageName;
        }
    }

    @Override
    protected void attachBaseContext(Context base) {
        String tag = Palette.prefs(base).getString("lang", "");
        if (tag.isEmpty()) {
            super.attachBaseContext(base);
            return;
        }
        Configuration configuration = new Configuration(base.getResources().getConfiguration());
        configuration.setLocale(Locale.forLanguageTag(tag));
        super.attachBaseContext(base.createConfigurationContext(configuration));
    }

    @Override
    public void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        runtimeUpdate = new RuntimeUpdate(this);
        pal = Palette.of(this);
        w = new Widgets(this, pal);
        if (savedInstanceState != null) {
            selectedRegionIndex = savedInstanceState.getInt("region", 1);
            startDeadline = savedInstanceState.getLong("startDeadline");
            stopping = savedInstanceState.getBoolean("stopping");
            stoppingRemote = savedInstanceState.getBoolean("stoppingRemote");
            restartStackAfterStop = savedInstanceState.getBoolean("restartStackAfterStop");
            maintenanceRequested = savedInstanceState.getBoolean("maintenanceRequested");
            maintenanceDelete = savedInstanceState.getString("maintenanceDelete");
            maintenanceDeadline = savedInstanceState.getLong("maintenanceDeadline");
            runtimeProbeAt = savedInstanceState.getLong("runtimeProbeAt", -1);
            selectedServerBuild = UpdateChecker.ServerBuild.from(savedInstanceState.getString("selectedServerCommit", ""),
                savedInstanceState.getString("selectedServerHash", ""));
            int phase = savedInstanceState.getInt("updatePhase");
            if (phase >= 0 && phase < Phase.values().length) updatePhase = Phase.values()[phase];
            screen = Screen.values()[savedInstanceState.getInt("screen", 0)];
            int[] stack = savedInstanceState.getIntArray("stack");
            if (stack != null) for (int value : stack) backStack.addLast(Screen.values()[value]);
            noClientDismissed = savedInstanceState.getBoolean("noClientDismissed");
            unModDone = savedInstanceState.getBoolean("unModDone");
            unDataDone = savedInstanceState.getBoolean("unDataDone");
            unFilesDone = savedInstanceState.getBoolean("unFilesDone");
            freshClientLog = savedInstanceState.getBoolean("freshClientLog");
            clientLogCaptureName = savedInstanceState.getString("clientLogCaptureName");
            exportCaptureCache = savedInstanceState.getString("exportCaptureCache");
            if (exportCaptureCache != null) {
                restoringExportCapture = true;
                String cacheName = exportCaptureCache;
                executeIfActive(executor, () -> {
                    byte[] restored = null;
                    try { restored = ExportCapture.load(getCacheDir(), cacheName); }
                    catch (IOException error) { record("Client log restore failed: " + error.getClass().getSimpleName()); }
                    byte[] result = restored;
                    postIfActive(() -> {
                        inAppLogcat = result;
                        restoringExportCapture = false;
                        if (exportAfterRestore) {
                            exportAfterRestore = false;
                            buildZip();
                        }
                    });
                });
            }
            playStep = savedInstanceState.getInt("playStep");
            vpnStartDeadline = savedInstanceState.getLong("vpnStartDeadline");
            playSawStart = savedInstanceState.getBoolean("playSawStart");
            modBusy = savedInstanceState.getBoolean("modBusy");
            modRestoring = savedInstanceState.getBoolean("modRestoring");
            if (modBusy) modLabelRes = modRestoring ? R.string.restoring : R.string.building;
            if (savedInstanceState.getBoolean("pendingMod")) {
                pendingModSelection = new ModSelection(savedInstanceState.getBoolean("pendingModGm"),
                    savedInstanceState.getBoolean("pendingModLua"), savedInstanceState.getString("pendingModGateMode", "off"),
                    savedInstanceState.getString("pendingModGateOrigin", ""));
            }
        } else {
            String savedPackage = getPreferences(MODE_PRIVATE).getString("regionPackage", "");
            int saved = -1;
            for (int index = 0; index < REGIONS.length; index++) {
                if (REGIONS[index].packageName.equals(savedPackage)) saved = index;
            }
            if (saved >= 0) {
                selectedRegionIndex = saved;
            } else {
                String[] names = new String[REGIONS.length];
                for (int index = 0; index < REGIONS.length; index++) names[index] = REGIONS[index].name;
                int detected = ClientPackages.detect(names, installedClients());
                if (detected >= 0) selectedRegionIndex = detected;
            }
        }
        long expires = runtimeUpdate.expires();
        if (expires > 0) {
            updatePhase = Phase.INSTALLING;
            updateStartedAt = SystemClock.elapsedRealtime() - Math.max(0, RuntimeUpdate.TIMEOUT_MS - (expires - System.currentTimeMillis()));
            updateDetail = getString(R.string.updating_runtime_to, currentVersion());
            ui.postDelayed(updateProgressPoll, 500);
        } else if (updatePhase == Phase.INSTALLING) {
            updatePhase = Phase.IDLE;
        }
        getWindow().setBackgroundDrawable(new ColorDrawable(pal.ground));
        getWindow().setStatusBarColor(Color.TRANSPARENT);
        getWindow().setNavigationBarColor(Color.TRANSPARENT);
        getWindow().setNavigationBarContrastEnforced(false);
        if (!pal.dark) {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        }
        host = new FrameLayout(this);
        if (pal.asc) host.setBackground(new UiKit.HatchDrawable(this, pal.ground, 0x14D4102F, true));
        else host.setBackgroundColor(pal.ground);
        scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setOverScrollMode(View.OVER_SCROLL_NEVER);
        content = w.column();
        scroll.addView(content, new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.WRAP));
        host.addView(scroll, new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.MATCH));
        host.setOnApplyWindowInsetsListener((view, insets) -> {
            host.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            return insets;
        });
        setContentView(host);
        host.requestApplyInsets();
        showAvailableUpdate();
        refreshWizard();
    }

    private void go(Screen target) {
        backStack.addLast(screen);
        screen = target;
        if (target == Screen.EXPORT) openExport();
        if (target == Screen.MOD) checkShizuku();
        if (target == Screen.ACCOUNT && !playerSynced && !accountChanging && !playerSyncing) {
            if (runtimeState.mode == RuntimeState.Mode.LOCAL) syncPlayers();
            else if (onlineServices == 0) requestMaintenance(null);
        }
        render();
        scroll.scrollTo(0, 0);
    }

    private void goBack() {
        if (backStack.isEmpty()) return;
        screen = backStack.removeLast();
        render();
        scroll.scrollTo(0, 0);
    }

    @Override
    public void onBackPressed() {
        if (!backStack.isEmpty()) goBack();
        else super.onBackPressed();
    }

    private void render() {
        if (content == null) return;
        appProgress = null;
        dependencyProgress = null;
        dependencyButton = null;
        runtimeChain = null;
        runtimeDetail = null;
        runtimePercent = null;
        runtimePhases = null;
        int offset = renderedScreen == screen ? scroll.getScrollY() : 0;
        content.removeAllViews();
        switch (screen) {
            case SETTINGS: renderSettings(); break;
            case ACCOUNT: renderAccount(); break;
            case REGION: renderRegion(); break;
            case DISPLAY: renderDisplay(); break;
            case LANGUAGE: renderLanguage(); break;
            case MOD: renderMod(); break;
            case DIAG: renderDiagnostics(); break;
            case EXPORT: renderExport(); break;
            case UNINSTALL: renderUninstall(); break;
            default:
                if (fullScreenWizard) renderWizard();
                else renderMain();
        }
        if (renderedScreen != screen && UiKit.animationsEnabled(this)) {
            content.setAlpha(0f);
            content.animate().alpha(1f).setDuration(120).start();
        }
        renderedScreen = screen;
        scroll.post(() -> { if (!destroyed) scroll.scrollTo(0, offset); });
    }

    private LinearLayout padded(float top) {
        LinearLayout box = w.column();
        box.setPadding(w.dp(20), w.dp(top), w.dp(20), w.dp(24));
        return box;
    }

    private void addSubScreenBar(CharSequence title) {
        content.addView(w.topBar(title, false, this::goBack, null, getString(R.string.back), null));
    }

    private boolean groupUp(int group) {
        if (onlineServices < 0) return false;
        if (group == 0) return serviceUp[0];
        if (group == 1) return serviceUp[1] && serviceUp[2];
        return serviceUp[3];
    }

    private int[] chainStates() {
        boolean starting = startDeadline != 0 && !stopping;
        int[] states = new int[CHAIN_NAMES.length];
        for (int group = 0; group < states.length; group++) {
            if (groupUp(group)) states[group] = UiKit.STATE_UP;
            else if (starting) states[group] = UiKit.STATE_BOOT;
            else if (lastTimedOut) states[group] = UiKit.STATE_BAD;
            else states[group] = UiKit.STATE_OFF;
        }
        return states;
    }

    private int headlineRes() {
        if (updatePhase != Phase.IDLE) return R.string.st_updating;
        if (startDeadline != 0) return stopping ? R.string.stopping : R.string.starting;
        if (lastTimedOut) return R.string.st_failed;
        if (onlineServices < 0) return R.string.checking_server;
        if (servicesReady()) return R.string.running;
        if (remoteStopped()) return R.string.stopped;
        if (onlineServices == 0) return R.string.stopped;
        return R.string.services;
    }

    private boolean runtimeOutdated() {
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        if (!setup.getBoolean("runtimeInstalled", false)) return false;
        UpdateChecker.ServerBuild published = cachedServerBuild();
        String installedRevision = setup.getString("serverRevision", "");
        return !currentVersion().equals(setup.getString("runtimeVersion", ""))
            || (published != null && !published.commit.equals(installedRevision));
    }

    private void renderMain() {
        content.addView(w.topBar("Infinite Loop", true, null, () -> go(Screen.SETTINGS), null, getString(R.string.settings)));
        if (availableTag != null) {
            String version = UpdateChecker.versionOfTag(availableTag);
            Button action = w.small(getString(appUpdating ? R.string.downloading : R.string.update_action), this::installAppUpdate);
            action.setEnabled(!appUpdating);
            content.addView(w.row(currentVersion() + " → " + version, null, pal.sub, action, null));
            if (appUpdating) content.addView(thinBar("app", appFraction));
        }
        if (runtimeOutdated() && updatePhase == Phase.IDLE) {
            Button action = w.small(getString(runtimeMetadataChecking ? R.string.checking_server : R.string.update_action), this::requestRuntimeUpdate);
            action.setEnabled(startDeadline == 0 && !runtimeMetadataChecking);
            UpdateChecker.ServerBuild build = cachedServerBuild();
            String revision = build == null ? null : getString(R.string.server_revision, build.commit.substring(0, 12));
            content.addView(w.row(getString(R.string.update_server, currentVersion()), revision, pal.sub, action, null));
        }
        UiKit.Band band = new UiKit.Band(this, pal);
        band.setPadding(w.dp(20), w.dp(26), w.dp(20), w.dp(40));
        LinearLayout head = new LinearLayout(this);
        head.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout.LayoutParams headlineParams = w.params(0, Widgets.WRAP);
        headlineParams.weight = 1;
        head.addView(w.headline(getString(headlineRes())), headlineParams);
        boolean allUp = servicesReady();
        boolean updating = updatePhase != Phase.IDLE;
        if (updating && updatePhase == Phase.INSTALLING) {
            runtimePercent = w.text(updateFraction >= 0 ? Math.round(updateFraction * 100) + "%" : "", 13, pal.sub);
            head.addView(runtimePercent);
        }
        else if (allUp && startDeadline == 0 && updatePhase == Phase.IDLE && runningSince != 0) {
            long minutes = (SystemClock.elapsedRealtime() - runningSince) / 60_000;
            if (minutes >= 1) head.addView(w.text(getString(R.string.minutes, (int) minutes), 13, pal.sub));
        }
        band.addView(head);
        UiKit.Chain chain = new UiKit.Chain(this, pal);
        if (updatePhase == Phase.INSTALLING) runtimeChain = chain;
        if (updating) {
            int stage = updatePhase == Phase.INSTALLING && updateStage >= 0 ? updateStage : 0;
            float within = updatePhase == Phase.INSTALLING && updateStage >= 0 ? updateInStage : -1f;
            int[] stageStates = new int[4];
            float[] stageFills = new float[4];
            for (int index = 0; index < 4; index++) {
                stageStates[index] = index < stage ? UiKit.STATE_UP : index == stage ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                stageFills[index] = index == stage ? within : -1f;
            }
            chain.set(new String[] {getString(R.string.upd_seg_prepare), getString(R.string.upd_seg_download),
                getString(R.string.upd_seg_unpack), getString(R.string.upd_seg_install)}, stageStates, stageFills);
        } else {
            chain.set(CHAIN_NAMES, chainStates());
        }
        band.addView(chain, w.params(Widgets.MATCH, Widgets.WRAP, 18, 0));
        String detail = null;
        int detailColor = pal.sub;
        if (updatePhase == Phase.INSTALLING) detail = updateDetail;
        else if (updatePhase != Phase.IDLE) detail = getString(R.string.checking_server);
        else if (errorText != null) {
            detail = errorText;
            detailColor = pal.bad;
        } else if (notice != null) detail = notice;
        if (detail != null) {
            TextView detailView = w.paragraph(detail, detailColor);
            if (updatePhase == Phase.INSTALLING) runtimeDetail = detailView;
            band.addView(detailView, w.params(Widgets.MATCH, Widgets.WRAP, 16, 0));
        }
        content.addView(band, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));

        LinearLayout actions = padded(14);
        boolean busy = startDeadline != 0 || updatePhase != Phase.IDLE;
        boolean partial = onlineServices > 0 && !allUp && !remoteStopped();
        String primaryLabel;
        boolean primaryEnabled = !busy;
        if (playStep != 0) {
            primaryLabel = getString(R.string.step_cancel);
            primaryEnabled = true;
        } else if (busy) {
            primaryLabel = getString(startDeadline != 0 ? (stopping ? R.string.stopping : R.string.starting) : R.string.st_updating);
        } else if (allUp) {
            boolean noClient = wizardBase == SetupFlow.Step.NO_CLIENT;
            primaryLabel = getString(noClient ? R.string.step_no_client : R.string.step_play);
            primaryEnabled = !noClient;
        } else if (lastTimedOut || partial) {
            primaryLabel = getString(R.string.ex_retry);
        } else {
            primaryLabel = getString(R.string.start_server);
        }
        Button primary = w.wide(UiKit.PRIMARY, primaryLabel, this::onPrimary);
        primary.setEnabled(primaryEnabled);
        actions.addView(primary);
        if (!busy && playStep == 0) {
            if (lastTimedOut) {
                actions.addView(w.wide(UiKit.OUTLINE, getString(R.string.export_logs), () -> go(Screen.EXPORT)));
            } else if (onlineServices > 0 && !remoteStopped()) {
                actions.addView(w.wide(UiKit.TONAL, getString(R.string.stop_server), () -> runTermuxStack(true)));
            }
        }
        content.addView(actions);

        content.addView(w.divider());
        String account = getString(R.string.set_account);
        int accountIndex = playerNames.indexOf(playerCurrent);
        if (accountIndex >= 0 && accountIndex < playerLabels.size()) account = playerLabels.get(accountIndex);
        content.addView(w.row(account, null, pal.sub, w.chevronBox(), () -> go(Screen.ACCOUNT)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.export_logs), null, pal.sub, w.iconBox(UiKit.Icon.TRAY, pal.sub), () -> go(Screen.EXPORT)));
        content.addView(w.divider());
    }

    private View thinBar(String key, float fraction) {
        UiKit.Progress bar = new UiKit.Progress(this, pal, 6);
        bar.set(key, fraction);
        if ("app".equals(key)) appProgress = bar;
        if ("dependency".equals(key)) dependencyProgress = bar;
        LinearLayout.LayoutParams params = w.params(Widgets.MATCH, w.dp(6), 4, 10);
        params.leftMargin = w.dp(20);
        params.rightMargin = w.dp(20);
        bar.setLayoutParams(params);
        return bar;
    }

    private void updateRuntimeProgress() {
        if (runtimeDetail != null) runtimeDetail.setText(updateDetail);
        if (runtimePercent != null) runtimePercent.setText(updateFraction >= 0 ? Math.round(updateFraction * 100) + "%" : "");
        if (runtimeChain != null) {
            if (fullScreenWizard) {
                String[] names = {getString(R.string.wiz_seg_termux), getString(R.string.wiz_seg_allow), getString(R.string.wiz_seg_paste), getString(R.string.wiz_seg_server)};
                runtimeChain.set(names, new int[] {UiKit.STATE_UP, UiKit.STATE_UP, UiKit.STATE_UP, UiKit.STATE_BOOT},
                    new float[] {-1f, -1f, -1f, updateFraction});
            } else {
                int stage = Math.max(0, updateStage);
                int[] states = new int[4];
                float[] fills = new float[4];
                for (int index = 0; index < 4; index++) {
                    states[index] = index < stage ? UiKit.STATE_UP : index == stage ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                    fills[index] = index == stage ? updateInStage : -1f;
                }
                runtimeChain.set(new String[] {getString(R.string.upd_seg_prepare), getString(R.string.upd_seg_download),
                    getString(R.string.upd_seg_unpack), getString(R.string.upd_seg_install)}, states, fills);
            }
        }
        if (runtimePhases != null) {
            String[] phases = {getString(R.string.wiz_ph_prepare), getString(R.string.wiz_ph_ubuntu), getString(R.string.wiz_ph_system),
                getString(R.string.wiz_ph_python), getString(R.string.wiz_ph_deploy)};
            for (int phase = 0; phase < phases.length; phase++) {
                int state = installPhase < 0 ? UiKit.STATE_OFF : phase < installPhase ? UiKit.STATE_UP : phase == installPhase ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                View old = runtimePhases.getChildAt(phase);
                if (old != null && !Integer.valueOf(state).equals(old.getTag())) {
                    View replacement = phaseRow(phases[phase], state);
                    replacement.setTag(state);
                    runtimePhases.removeViewAt(phase);
                    runtimePhases.addView(replacement, phase);
                }
            }
        }
    }

    private void renderWizard() {
        content.addView(w.topBar(getString(R.string.wiz_title), true, null, null, null, null));
        boolean installing = updatePhase != Phase.IDLE;
        int index;
        int titleRes;
        CharSequence hint;
        int currentState = UiKit.STATE_NOW;
        switch (wizardBase) {
            case TERMUX_MISSING: index = 0; titleRes = R.string.wiz_t_termux; hint = getString(R.string.step_termux_missing_hint); break;
            case TERMUX_PERMISSION: index = 1; titleRes = R.string.wiz_t_allow; hint = getString(R.string.step_termux_permission_hint); break;
            case TERMUX_BOOTSTRAP: index = 2; titleRes = R.string.wiz_t_paste; hint = getString(R.string.step_termux_bootstrap_hint); break;
            case TERMUX_CONFIRM: index = 2; titleRes = R.string.wiz_t_confirm; hint = getString(R.string.step_termux_confirm_hint); break;
            case RUNTIME: index = 3; titleRes = R.string.wiz_t_server; hint = getString(R.string.step_runtime_hint); break;
            default: index = 4; titleRes = R.string.wiz_t_noclient; hint = getString(R.string.step_no_client_hint); break;
        }
        boolean failedView = false;
        if (setupFinished) {
            index = 4;
            titleRes = R.string.wiz_t_ready;
            hint = getString(R.string.step_play_hint);
        } else if (installing) {
            index = 3;
            titleRes = R.string.wiz_t_install;
            hint = updatePhase == Phase.INSTALLING ? updateDetail : getString(R.string.checking_server);
            currentState = UiKit.STATE_BOOT;
        } else if (setupFailed) {
            index = 3;
            titleRes = R.string.update_failed;
            hint = errorText == null ? "" : errorText;
            currentState = UiKit.STATE_BAD;
            failedView = true;
        }
        UiKit.Band band = new UiKit.Band(this, pal);
        band.setPadding(w.dp(20), w.dp(26), w.dp(20), w.dp(40));
        band.addView(w.headline(getString(titleRes)));
        TextView hintView = w.paragraph(hint, failedView ? pal.bad : pal.sub);
        if (updatePhase == Phase.INSTALLING) runtimeDetail = hintView;
        band.addView(hintView, w.params(Widgets.MATCH, Widgets.WRAP, 10, 0));
        UiKit.Chain chain = new UiKit.Chain(this, pal);
        if (updatePhase == Phase.INSTALLING) runtimeChain = chain;
        String[] names = {getString(R.string.wiz_seg_termux), getString(R.string.wiz_seg_allow), getString(R.string.wiz_seg_paste), getString(R.string.wiz_seg_server)};
        int[] states = new int[4];
        for (int segment = 0; segment < 4; segment++) {
            states[segment] = segment < index ? UiKit.STATE_UP : segment == index ? currentState : UiKit.STATE_OFF;
        }
        float[] fills = {-1f, -1f, -1f, installing && updatePhase == Phase.INSTALLING ? updateFraction : -1f};
        chain.set(names, states, fills);
        band.addView(chain, w.params(Widgets.MATCH, Widgets.WRAP, 22, 0));
        content.addView(band, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));

        LinearLayout body = padded(14);
        if (installing) {
            runtimePhases = body;
            String[] phases = {getString(R.string.wiz_ph_prepare), getString(R.string.wiz_ph_ubuntu), getString(R.string.wiz_ph_system),
                getString(R.string.wiz_ph_python), getString(R.string.wiz_ph_deploy)};
            for (int phase = 0; phase < phases.length; phase++) {
                int state = installPhase < 0 ? UiKit.STATE_OFF : phase < installPhase ? UiKit.STATE_UP : phase == installPhase ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                body.addView(phaseRow(phases[phase], state));
            }
        } else if (setupFinished) {
            body.addView(w.wide(UiKit.PRIMARY, getString(R.string.wiz_start), () -> {
                setupFinished = false;
                notice = null;
                refreshWizard();
            }));
        } else if (setupFailed) {
            body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_retry), () -> {
                setupFailed = false;
                errorText = null;
                requestRuntimeUpdate();
            }));
            body.addView(w.wide(UiKit.OUTLINE, getString(R.string.export_logs), () -> go(Screen.EXPORT)));
        } else {
            if (wizardBase == SetupFlow.Step.TERMUX_BOOTSTRAP) {
                TextView command = w.mono(SetupFlow.BOOTSTRAP_COMMAND, 11, pal.sub);
                command.setPadding(w.dp(12), w.dp(10), w.dp(12), w.dp(10));
                command.setBackground(UiKit.rect(pal.tonal, w.dp(pal.asc ? 2 : 6), 0, 0));
                body.addView(command, w.params(Widgets.MATCH, Widgets.WRAP, 0, 14));
            }
            String label = dependencyBusy ? dependencyStatus
                : wizardBase == SetupFlow.Step.NO_CLIENT ? getString(R.string.wiz_recheck) : stripNumber(getString(wizardStep.labelRes));
            Button primary = w.wide(UiKit.PRIMARY, label, this::onWizard);
            if (dependencyBusy) dependencyButton = primary;
            primary.setEnabled(!dependencyBusy);
            body.addView(primary);
            if (dependencyBusy) body.addView(thinBar("dependency", dependencyFraction), w.params(Widgets.MATCH, w.dp(6), 0, 10));
            if (wizardBase == SetupFlow.Step.TERMUX_CONFIRM) {
                body.addView(w.wide(UiKit.OUTLINE, getString(R.string.wiz_recopy), this::copyBootstrap));
            }
            if (!dependencyBusy) {
                Button skip = w.button(UiKit.LINK, getString(R.string.skip_setup), () -> {
                    if (wizardBase == SetupFlow.Step.NO_CLIENT) noClientDismissed = true;
                    else getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", true).apply();
                    refreshWizard();
                });
                LinearLayout.LayoutParams skipParams = w.params(Widgets.WRAP, w.dp(48), 6, 0);
                skipParams.gravity = Gravity.CENTER_HORIZONTAL;
                body.addView(skip, skipParams);
            }
        }
        content.addView(body);
    }

    private static String stripNumber(String label) {
        return label.replaceFirst("^\\d+\\s*[·.]\\s*", "");
    }

    private View phaseRow(String label, int state) {
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(w.dp(44));
        row.addView(new UiKit.Mark(this, pal, state));
        LinearLayout.LayoutParams params = w.params(Widgets.WRAP, Widgets.WRAP);
        params.leftMargin = w.dp(14);
        row.addView(w.text(label, 15, state == UiKit.STATE_OFF ? pal.sub : pal.ink), params);
        return row;
    }

    private void renderSettings() {
        addSubScreenBar(getString(R.string.settings));
        String accountSub = null;
        int accountIndex = playerNames.indexOf(playerCurrent);
        if (accountIndex >= 0 && accountIndex < playerLabels.size()) accountSub = playerLabels.get(accountIndex);
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.set_account), accountSub, pal.sub, w.chevronBox(), () -> go(Screen.ACCOUNT)));
        content.addView(w.divider());
        String regionSub = REGIONS[selectedRegionIndex].name;
        if (customServer()) regionSub += " · " + getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "");
        content.addView(w.row(getString(R.string.region), regionSub, pal.sub, w.chevronBox(), () -> go(Screen.REGION)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.set_display), themeLabel(Palette.theme(this)) + " · " + languageLabel(), pal.sub, w.chevronBox(), () -> go(Screen.DISPLAY)));
        content.addView(w.divider());
        SharedPreferences mods = getSharedPreferences("client-mods", MODE_PRIVATE);
        List<String> enabled = new ArrayList<>();
        if (mods.getBoolean("gm", false)) enabled.add(getString(R.string.gm_menu));
        if (mods.getBoolean("lua", false)) enabled.add(getString(R.string.lua_mods));
        content.addView(w.row(getString(R.string.set_mod), enabled.isEmpty() ? "–" : String.join(" · ", enabled), pal.sub, w.chevronBox(), () -> go(Screen.MOD)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.diagnostics), null, pal.sub, w.chevronBox(), () -> go(Screen.DIAG)));
        content.addView(w.divider());
        String updateSub = updateChecking ? getString(R.string.progress_check)
            : updateCheckFailed ? getString(R.string.update_check_failed)
            : !updateChecked ? getString(R.string.update_unchecked)
            : availableTag != null ? currentVersion() + " → " + UpdateChecker.versionOfTag(availableTag) : getString(R.string.up_to_date);
        long lastSuccess = getSharedPreferences("app-update", MODE_PRIVATE).getLong("lastSuccess", 0);
        if (lastSuccess > 0) updateSub += "\n" + getString(R.string.update_last_success, java.text.DateFormat.getDateTimeInstance().format(new java.util.Date(lastSuccess)));
        View trailing = availableTag != null ? w.trailingGroup(w.dot(pal.asc ? 0xFFFF4562 : pal.brand), w.chevronBox()) : w.chevronBox();
        content.addView(w.row(getString(R.string.set_update), updateSub, pal.sub, trailing, () -> {
            if (availableTag != null) installAppUpdate();
            else checkAppUpdate();
        }));
        content.addView(w.divider());
        String runtime = getSharedPreferences("setup", MODE_PRIVATE).getString("runtimeVersion", "");
        String revision = getSharedPreferences("setup", MODE_PRIVATE).getString("serverRevision", "");
        String installed = runtime.isEmpty() ? currentVersion() : currentVersion() + " · " + runtime;
        if (revision.matches("[0-9a-f]{40}")) installed += " · " + getString(R.string.server_revision, revision.substring(0, 12));
        content.addView(w.row(getString(R.string.set_version), installed, pal.sub, null, null));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.set_uninstall), null, pal.sub, w.chevronBox(), () -> go(Screen.UNINSTALL)));
        content.addView(w.divider());
    }

    private String themeLabel(String theme) {
        switch (theme) {
            case Palette.THEME_DARK: return getString(R.string.theme_dark);
            case Palette.THEME_LIGHT: return getString(R.string.theme_light);
            case Palette.THEME_ASC: return getString(R.string.theme_asc);
            default: return getString(R.string.theme_system);
        }
    }

    private String languageLabel() {
        String tag = Palette.prefs(this).getString("lang", "");
        for (int index = 1; index < LANGUAGE_TAGS.length; index++) {
            if (LANGUAGE_TAGS[index].equals(tag)) return LANGUAGE_NAMES[index];
        }
        return getString(R.string.theme_system);
    }

    private void renderRegion() {
        addSubScreenBar(getString(R.string.region));
        content.addView(w.divider());
        for (int index = 0; index < REGIONS.length; index++) {
            int position = index;
            content.addView(w.radioRow(REGIONS[index].name, null, index == selectedRegionIndex, () -> {
                stopRelayVpn();
                selectedRegionIndex = position;
                getPreferences(MODE_PRIVATE).edit().putString("regionPackage", REGIONS[position].packageName).apply();
                refreshWizard();
            }));
            content.addView(w.divider());
        }
        SharedPreferences prefs = getSharedPreferences("public-server", MODE_PRIVATE);
        boolean enabled = prefs.getBoolean("enabled", false);
        LinearLayout body = padded(18);
        EditText address = accountField(getString(R.string.public_address_hint));
        address.setText(prefs.getString("address", ""));
        address.setEnabled(enabled);
        address.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence text, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence text, int start, int before, int count) { }
            @Override public void afterTextChanged(android.text.Editable text) {
                prefs.edit().putString("address", text.toString().trim()).apply();
                stopRelayVpn();
            }
        });
        content.addView(w.toggleRow(getString(R.string.custom_server), getString(R.string.custom_server_note), enabled, checked -> {
            prefs.edit().putBoolean("enabled", checked).apply();
            stopRelayVpn();
            errorText = null;
            render();
        }));
        content.addView(w.divider());
        body.addView(address);
        if (errorText != null) body.addView(w.paragraph(errorText, pal.bad), w.params(Widgets.MATCH, Widgets.WRAP, 0, 12));
        content.addView(body);
    }

    private void renderAccount() {
        addSubScreenBar(getString(R.string.set_account));
        content.addView(w.section(getString(R.string.player)));
        boolean databaseUp = runtimeState.mode == RuntimeState.Mode.LOCAL && runtimeState.databasePassword != null;
        boolean canDelete = runtimeStatusInstalled && !accountChanging && !maintenanceRequested;
        SwipeRow.Group group = new SwipeRow.Group();
        content.addView(w.divider());
        for (int index = 0; index < playerNames.size(); index++) {
            String name = playerNames.get(index);
            String label = playerLabels.get(index);
            boolean current = name.equals(playerCurrent);
            LinearLayout row = w.radioRow(label, null, current, () -> {
                if (!current) selectPlayer(name);
            });
            // The account in use cannot be deleted, so its row neither slides nor reacts to a long press.
            content.addView(current || !canDelete ? row
                : new SwipeRow(this, pal, w, row, getString(R.string.un_delete), group, () -> confirmDeleteAccount(name, label)));
            content.addView(w.divider());
        }
        content.addView(w.row(getString(R.string.account_add), databaseUp ? null : getString(R.string.account_needs_server), pal.sub, null, () -> {
            if (databaseUp) showAddAccountDialog();
        }));
        content.addView(w.divider());
    }

    private void renderDisplay() {
        addSubScreenBar(getString(R.string.set_display));
        content.addView(w.section(getString(R.string.theme)));
        String current = Palette.theme(this);
        String[] themes = {Palette.THEME_SYSTEM, Palette.THEME_DARK, Palette.THEME_LIGHT, Palette.THEME_ASC};
        for (String theme : themes) {
            content.addView(w.divider());
            LinearLayout row = w.radioRow(themeLabel(theme), null, theme.equals(current), () -> {
                if (theme.equals(Palette.theme(this))) return;
                Palette.prefs(this).edit().putString("theme", theme).apply();
                recreate();
            });
            if (theme.equals(Palette.THEME_ASC) && !pal.asc) {
                ((TextView) ((LinearLayout) row.getChildAt(0)).getChildAt(0)).setTextColor(pal.sub);
            }
            content.addView(row);
        }
        content.addView(w.divider());
        content.addView(w.section(getString(R.string.language)));
        content.addView(w.divider());
        content.addView(w.row(languageLabel(), null, pal.sub, w.chevronBox(), () -> go(Screen.LANGUAGE)));
        content.addView(w.divider());
    }

    private void renderLanguage() {
        addSubScreenBar(getString(R.string.language));
        String current = Palette.prefs(this).getString("lang", "");
        for (int index = 0; index < LANGUAGE_TAGS.length; index++) {
            String tag = LANGUAGE_TAGS[index];
            content.addView(w.divider());
            content.addView(w.radioRow(index == 0 ? getString(R.string.theme_system) : LANGUAGE_NAMES[index], null, tag.equals(current), () -> {
                if (tag.equals(Palette.prefs(this).getString("lang", ""))) return;
                Palette.prefs(this).edit().putString("lang", tag).apply();
                recreate();
            }));
        }
        content.addView(w.divider());
    }

    private void renderMod() {
        addSubScreenBar(getString(R.string.set_mod));
        boolean termuxInstalled = installed(TERMUX_PACKAGE);
        boolean termuxDisabled = termuxInstalled && packageDisabled(TERMUX_PACKAGE);
        boolean termuxPerm = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
        boolean termuxReady = termuxInstalled && !termuxDisabled && termuxPerm && termuxStatusReady && runtimeStatusInstalled;
        boolean shizuku = installed(Dependencies.Kind.SHIZUKU.packageName);

        int[] segStates = new int[3];
        if (!termuxInstalled || termuxDisabled || !termuxPerm || !termuxReady) {
            segStates[0] = termuxDisabled ? UiKit.STATE_BAD : UiKit.STATE_NOW;
            segStates[1] = UiKit.STATE_OFF;
            segStates[2] = UiKit.STATE_OFF;
        } else if (!shizuku || !Boolean.TRUE.equals(shizukuRunning)) {
            segStates[0] = UiKit.STATE_UP;
            segStates[1] = shizukuChecking ? UiKit.STATE_BOOT : (Boolean.FALSE.equals(shizukuRunning) || shizukuUnauthorized) ? UiKit.STATE_BAD : UiKit.STATE_NOW;
            segStates[2] = UiKit.STATE_OFF;
        } else {
            segStates[0] = UiKit.STATE_UP;
            segStates[1] = UiKit.STATE_UP;
            segStates[2] = modBusy ? UiKit.STATE_BOOT : UiKit.STATE_NOW;
        }
        UiKit.Band chainBand = new UiKit.Band(this, pal);
        chainBand.setPadding(w.dp(18), w.dp(14), w.dp(18), w.dp(14));
        UiKit.Chain chain = new UiKit.Chain(this, pal);
        chain.set(new String[] {getString(R.string.mod_seg_termux), getString(R.string.mod_seg_shizuku), getString(R.string.mod_seg_apply)},
            segStates, new float[] {-1f, -1f, -1f});
        chainBand.addView(chain);
        content.addView(chainBand, w.params(Widgets.MATCH, Widgets.WRAP, 0, 0));

        content.addView(w.divider());
        View trailing = null;
        if (!shizuku) {
            Button install = w.small(dependencyBusy ? dependencyStatus : getString(R.string.install), () -> installDependency(Dependencies.Kind.SHIZUKU));
            if (dependencyBusy) dependencyButton = install;
            install.setEnabled(!dependencyBusy);
            trailing = install;
        }
        String shizukuSub = !shizuku ? getString(R.string.shizuku_missing)
            : shizukuChecking ? getString(R.string.shizuku_checking)
            : Boolean.TRUE.equals(shizukuRunning) ? getString(R.string.shizuku_running)
            : Boolean.FALSE.equals(shizukuRunning) ? getString(R.string.shizuku_stopped)
            : shizukuUnauthorized ? getString(R.string.shizuku_unauthorized)
            : null;
        int shizukuColor = !shizuku || Boolean.FALSE.equals(shizukuRunning) || shizukuUnauthorized ? pal.boot : Boolean.TRUE.equals(shizukuRunning) ? pal.up : pal.sub;
        content.addView(w.row("Shizuku", shizukuSub, shizukuColor, trailing, shizuku ? () -> { shizukuPrompt = true; checkShizuku(); } : null));
        if (dependencyBusy) content.addView(thinBar("dependency", dependencyFraction));
        content.addView(w.divider());
        SharedPreferences prefs = getSharedPreferences("client-mods", MODE_PRIVATE);
        content.addView(w.toggleRow(getString(R.string.gm_menu), null, prefs.getBoolean("gm", false), checked -> {
            prefs.edit().putBoolean("gm", checked).apply();
            modLabelRes = R.string.apply_mods;
            render();
        }));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.lua_mods), null, prefs.getBoolean("lua", false), checked -> {
            prefs.edit().putBoolean("lua", checked).apply();
            modLabelRes = R.string.apply_mods;
            render();
        }));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.gate_mod), null, prefs.getBoolean("gate", false), checked -> {
            prefs.edit().putBoolean("gate", checked).apply();
            modLabelRes = R.string.apply_mods;
            render();
        }));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.open_lua_folder), "Download/InfiniteLoop/mod-staging", pal.sub, w.iconBox(UiKit.Icon.FOLDER, pal.sub),
            () -> openFolder("Download/InfiniteLoop/mod-staging")));
        content.addView(w.divider());
        LinearLayout body = padded(18);
        if (errorText != null) body.addView(w.paragraph(errorText, pal.bad), w.params(Widgets.MATCH, Widgets.WRAP, 0, 12));

        String primaryLabel;
        boolean primaryEnabled = updatePhase == Phase.IDLE && !modBusy && !dependencyBusy && !runtimeMetadataChecking;
        Runnable primaryAction;
        if (!termuxInstalled) {
            primaryLabel = stripNumber(getString(R.string.step_termux_missing));
            primaryAction = () -> installDependency(Dependencies.Kind.TERMUX);
        } else if (termuxDisabled) {
            primaryLabel = getString(R.string.mod_step_termux_enable);
            primaryAction = () -> openAppSettings(TERMUX_PACKAGE);
        } else if (!termuxPerm) {
            primaryLabel = getString(R.string.mod_step_termux_perm);
            primaryAction = this::requestTermuxPermissionWithFallback;
        } else if (!termuxReady) {
            primaryLabel = getString(R.string.mod_step_finish_setup);
            primaryAction = () -> {
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", false).apply();
                backStack.clear();
                screen = Screen.MAIN;
                refreshWizard();
            };
        } else if (!shizuku) {
            primaryLabel = dependencyBusy ? dependencyStatus : getString(R.string.install_shizuku);
            primaryAction = () -> installDependency(Dependencies.Kind.SHIZUKU);
        } else if (shizukuChecking) {
            primaryLabel = getString(R.string.shizuku_checking);
            primaryEnabled = false;
            primaryAction = () -> { };
        } else if (!Boolean.TRUE.equals(shizukuRunning)) {
            primaryLabel = getString(Boolean.FALSE.equals(shizukuRunning) ? R.string.mod_step_shizuku_open : R.string.mod_step_shizuku_allow);
            primaryAction = this::launchShizuku;
        } else {
            primaryLabel = getString(modLabelRes);
            primaryAction = () -> {
                String mode = prefs.getBoolean("gate", false) ? (customServer() ? "remote" : "local") : "off";
                String origin = mode.equals("local") ? "http://127.0.0.1:8080" : mode.equals("remote") ? customAddress() : "";
                if (origin == null) { reportError("MOD_GATE", getString(R.string.public_address_invalid)); return; }
                runTermuxMods(new ModSelection(prefs.getBoolean("gm", false), prefs.getBoolean("lua", false), mode, origin));
            };
        }
        Button apply = w.wide(UiKit.PRIMARY, primaryLabel, primaryAction);
        apply.setEnabled(primaryEnabled);
        body.addView(apply);
        content.addView(body);
    }

    // The custom server is a layer over the selected region: the region keeps choosing the client, and
    // its login gate is pointed at the address below. When it is on, starting the server runs the relay only.
    private boolean customServer() {
        return getSharedPreferences("public-server", MODE_PRIVATE).getBoolean("enabled", false);
    }

    private String customAddress() {
        String value = getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "").trim();
        return RuntimeState.origin(value);
    }

    // Counts the server as ready when the services this mode needs are up.
    private boolean servicesReady() {
        if (!runtimeState.matches(customServer(), customAddress())) return false;
        if (customServer()) return serviceUp[SERVICE_PORTS.length - 1];
        return onlineServices == SERVICE_PORTS.length;
    }

    private boolean remoteStopped() {
        return customServer() && onlineServices >= 0
            && runtimeState.stopComplete(true, serviceUp[SERVICE_PORTS.length - 1], onlineServices);
    }

    private boolean playerReady() {
        return playerSynced || customServer();
    }

    private void renderDiagnostics() {
        addSubScreenBar(getString(R.string.diagnostics));
        String[] ports = {"27017", "8080 / 2335", "18084"};
        for (int group = 0; group < CHAIN_NAMES.length; group++) {
            content.addView(w.divider());
            boolean up = groupUp(group);
            TextView port = w.mono(ports[group], 12, pal.sub);
            TextView status = w.text(onlineServices < 0 ? "…" : getString(up ? R.string.svc_up : R.string.svc_down), 13, up ? pal.up : pal.sub);
            status.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            content.addView(w.row(CHAIN_NAMES[group], null, pal.sub, w.trailingGroup(port, status), null));
        }
        content.addView(w.divider());
        LinearLayout body = padded(18);
        body.addView(w.wide(UiKit.OUTLINE, getString(R.string.run_diag), () -> {
            checkServices();
            showDialog(getString(R.string.diagnostics), diagnosticsText(), getString(R.string.ok), null, false);
        }));
        content.addView(body);
    }

    private void openExport() {
        if (exportPhase == 1) return;
        if (exportPhase != 0) exportPhase = 0;
        exportSizes = null;
        Uri folder = savedLogFolder();
        if (folder == null) return;
        String appText = diagnosticsText() + "\n" + recentLogSnapshot();
        executeIfActive(executor, () -> {
            long[] sizes = LogZip.sizes(getContentResolver(), folder, appText);
            postIfActive(() -> {
                exportSizes = sizes;
                if (screen == Screen.EXPORT) render();
            });
        });
    }

    private void renderExport() {
        addSubScreenBar(getString(R.string.ex_title));
        if (exportPhase == 2 && exportResult != null) {
            UiKit.Band band = new UiKit.Band(this, pal);
            band.setPadding(w.dp(20), w.dp(26), w.dp(20), w.dp(40));
            band.addView(w.headline(getString(R.string.ex_done)));
            band.addView(w.mono(exportResult.name, 12, pal.ink), w.params(Widgets.MATCH, Widgets.WRAP, 14, 0));
            if (exportResult.failures > 0) band.addView(w.text(getString(R.string.ex_partial, exportResult.failures), 13, pal.sub));
            band.addView(w.text(LogZip.size(exportResult.size) + " · Download/InfiniteLoop", 13, pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 6, 0));
            content.addView(band, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));
            LinearLayout body = padded(14);
            body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_share), this::shareZip));
            body.addView(w.wide(UiKit.OUTLINE, getString(R.string.ex_open), () -> openFolder("Download/InfiniteLoop")));
            content.addView(body);
            return;
        }
        String[] names = {getString(R.string.ex_client), getString(R.string.ex_server), getString(R.string.ex_install), getString(R.string.ex_app)};
        if (exportPhase == 1 || exportPhase == 3) {
            String[] steps = {names[0], names[1], names[2], names[3], getString(R.string.ex_zip)};
            content.addView(w.divider());
            for (int row = 0; row < steps.length; row++) {
                int state = exportPhase == 3 && row == exportStep ? UiKit.STATE_BAD
                    : row < exportStep ? UiKit.STATE_UP : row == exportStep ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                View line = phaseRow(steps[row], state);
                line.setPadding(w.dp(20), 0, w.dp(20), 0);
                content.addView(line);
                content.addView(w.divider());
            }
            LinearLayout body = padded(14);
            if (exportPhase == 1 && exportStep == 0) body.addView(w.paragraph(getString(R.string.collecting_log), pal.sub));
            if (exportPhase == 3) {
                body.addView(w.paragraph(getString(R.string.ex_failed), pal.bad));
                body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_retry), this::startExport), w.params(Widgets.MATCH, w.dp(52), 14, 0));
            }
            content.addView(body);
            return;
        }
        TextView lead = w.paragraph(getString(R.string.ex_includes), pal.sub);
        lead.setPadding(w.dp(20), w.dp(8), w.dp(20), w.dp(14));
        content.addView(lead);
        content.addView(w.divider());
        for (int row = 0; row < names.length; row++) {
            String size = exportSizes != null && row > 0 ? LogZip.size(exportSizes[row - 1]) : "";
            content.addView(w.row(names[row], null, pal.sub, w.mono(size, 12, pal.sub), null));
            content.addView(w.divider());
        }
        LinearLayout body = padded(18);
        body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_go), this::startExport));
        body.addView(w.paragraph(getString(R.string.ex_where), pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        content.addView(body);
    }

    private void renderUninstall() {
        addSubScreenBar(getString(R.string.set_uninstall));
        TextView lead = w.paragraph(getString(R.string.un_lead), pal.sub);
        lead.setPadding(w.dp(20), w.dp(8), w.dp(20), w.dp(14));
        content.addView(lead);
        if (errorText != null) {
            TextView error = w.paragraph(errorText, pal.bad);
            error.setPadding(w.dp(20), 0, w.dp(20), w.dp(12));
            content.addView(error);
        }
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_stop), null, onlineServices == 0, getString(R.string.un_run), onlineServices > 0 && startDeadline == 0, () -> runTermuxStack(true)));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_mod), getString(R.string.un_mod_hint), unModDone, getString(R.string.un_run), !modBusy && updatePhase == Phase.IDLE, () ->
            runTermuxMods(new ModSelection(false, false))));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_data), getString(R.string.un_data_hint), unDataDone, getString(R.string.un_delete), unBusy == 0, () ->
            showDialog(getString(R.string.un_confirm_title), getString(R.string.un_confirm_body), getString(R.string.un_delete), this::deleteServerData, true)));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_files), "Download/InfiniteLoop", unFilesDone, getString(R.string.un_delete), unBusy == 0, () ->
            showDialog(getString(R.string.un_files), getString(R.string.un_confirm_files), getString(R.string.un_delete), this::deleteSharedFiles, true)));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_app), getString(R.string.un_app_hint), false, getString(R.string.un_open), true, () ->
            startActivity(new Intent(Intent.ACTION_DELETE, Uri.parse("package:" + getPackageName())))));
        content.addView(w.divider());
        TextView note = w.paragraph(getString(R.string.un_note), pal.sub);
        note.setPadding(w.dp(20), w.dp(16), w.dp(20), w.dp(24));
        content.addView(note);
    }

    private View unRow(String title, String sub, boolean done, String action, boolean enabled, Runnable click) {
        View trailing;
        if (done) {
            TextView mark = w.text(getString(R.string.un_done), 13, pal.up);
            mark.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            trailing = mark;
        } else {
            Button button = w.small(action, click);
            button.setEnabled(enabled);
            trailing = button;
        }
        return w.row(title, sub, pal.sub, trailing, null);
    }

    private void showDialog(CharSequence title, CharSequence body, CharSequence positive, Runnable yes, boolean cancellable) {
        TextView message = w.paragraph(body, pal.sub);
        message.setPadding(0, w.dp(12), w.dp(8), w.dp(8));
        showDialog(title, message, positive, () -> {
            if (yes != null) yes.run();
            return true;
        }, cancellable, cancellable ? pal.bad : pal.ink);
    }

    /** The app's dialog frame around {@code body}. {@code yes} returns false to keep the dialog open. */
    private void showDialog(CharSequence title, View body, CharSequence positive, java.util.function.BooleanSupplier yes,
                            boolean cancellable, int positiveColor) {
        Dialog dialog = new Dialog(this);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        LinearLayout box = w.column();
        box.setPadding(w.dp(24), w.dp(24), w.dp(16), w.dp(12));
        box.setBackground(UiKit.rect(pal.band, w.dp(pal.asc ? 2 : 10), pal.rule, w.dp(1)));
        TextView heading = w.text(title, 19, pal.ink);
        heading.setTypeface(UiKit.display(pal));
        box.addView(heading);
        box.addView(body);
        LinearLayout buttons = new LinearLayout(this);
        buttons.setGravity(Gravity.END);
        if (cancellable) {
            Button cancel = w.button(UiKit.LINK, getString(R.string.cancel), dialog::dismiss);
            cancel.setTextColor(pal.sub);
            cancel.setPaintFlags(cancel.getPaintFlags() & ~Paint.UNDERLINE_TEXT_FLAG);
            buttons.addView(cancel, w.params(Widgets.WRAP, w.dp(48)));
        }
        Button confirm = w.button(UiKit.LINK, positive, () -> {
            if (yes.getAsBoolean()) dialog.dismiss();
        });
        confirm.setTextColor(positiveColor);
        confirm.setPaintFlags(confirm.getPaintFlags() & ~Paint.UNDERLINE_TEXT_FLAG);
        buttons.addView(confirm, w.params(Widgets.WRAP, w.dp(48)));
        box.addView(buttons);
        dialog.setContentView(box);
        dialog.getWindow().setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        dialog.getWindow().setSoftInputMode(android.view.WindowManager.LayoutParams.SOFT_INPUT_STATE_VISIBLE);
        dialog.show();
        int width = Math.min(getResources().getDisplayMetrics().widthPixels - w.dp(40), w.dp(360));
        dialog.getWindow().setLayout(width, Widgets.WRAP);
    }

    private void onPrimary() {
        if (playStep != 0) {
            togglePlay();
            return;
        }
        if (startDeadline != 0 || updatePhase != Phase.IDLE || maintenanceRequested || accountChanging) return;
        if (servicesReady()) {
            togglePlay();
        } else {
            lastTimedOut = false;
            errorText = null;
            notice = null;
            runTermuxStack(false);
        }
    }

    private void checkServices() {
        ui.removeCallbacks(probe);
        if (!visible || probing) return;
        long now = SystemClock.elapsedRealtime();
        boolean pending = getSharedPreferences("termux-operations", MODE_PRIVATE).contains(RUNTIME_STATE_ACTION);
        if (RuntimeState.probeDue(now, runtimeProbeAt, pending, PROBE_INTERVAL_MS)) {
            runtimeProbeAt = now;
            queryRuntimeState();
        }
        probing = true;
        executeIfActive(executor, () -> {
            boolean[] up = new boolean[SERVICE_PORTS.length];
            int online = 0;
            StringBuilder details = new StringBuilder();
            for (int i = 0; i < SERVICE_PORTS.length; i++) {
                up[i] = reachable("127.0.0.1", SERVICE_PORTS[i]);
                if (up[i]) online++;
                if (i > 0) details.append(';');
                details.append(SERVICE_PORTS[i]).append(up[i] ? " online" : " offline");
            }
            int count = online;
            postIfActive(() -> {
                System.arraycopy(up, 0, serviceUp, 0, up.length);
                showProgress(count, details.toString());
            });
        });
    }

    private void showProgress(int online, String details) {
        probing = false;
        if (!visible) return;
        lastServiceCheckAt = SystemClock.elapsedRealtime();
        ui.postDelayed(probe, startDeadline != 0 || maintenanceRequested ? PROBE_INTERVAL_MS : IDLE_PROBE_INTERVAL_MS);
        if (onlineServices != online) record("Services: " + online + "/" + SERVICE_PORTS.length + " online");
        onlineServices = online;
        if (servicesReady()) {
            if (runningSince == 0) runningSince = SystemClock.elapsedRealtime();
        } else {
            runningSince = 0;
        }
        if (!serviceUp[0] && screen != Screen.ACCOUNT) playerSynced = false;
        if (serviceUp[0] && runtimeState.mode == RuntimeState.Mode.LOCAL && !playerSynced && !playerSyncing && !accountChanging) {
            syncPlayers();
        }
        if (maintenanceRequested && SystemClock.elapsedRealtime() >= maintenanceDeadline) {
            maintenanceRequested = accountDeleting = false;
            maintenanceDelete = null;
            reportError("ACCOUNT_DELETE", "Database maintenance did not start");
        }
        if (serviceUp[0] && !accountChanging && (runtimeState.mode == RuntimeState.Mode.RECOVERY
            || maintenanceRequested && runtimeState.mode == RuntimeState.Mode.MAINTENANCE))
            runAccountMaintenance();
        if (screen == Screen.ACCOUNT && termuxStatusReady && runtimeStatusInstalled && online == 0
            && !playerSynced && !maintenanceRequested && !accountChanging && updatePhase == Phase.IDLE && startDeadline == 0
            && !accountMaintenanceAttempted) requestMaintenance(null);
        if (updatePhase == Phase.CHECKING_SERVICES) {
            if (online == 0) { dispatchRuntimeUpdate(); return; }
            updatePhase = Phase.STOPPING;
            runTermuxStack(true);
            if (startDeadline == 0) finishRuntimeUpdate(false, "Could not stop server");
            return;
        }
        boolean ready = servicesReady();
        boolean finished = startDeadline != 0 && (stopping ? runtimeState.stopComplete(stoppingRemote, serviceUp[SERVICE_PORTS.length - 1], online) : ready);
        boolean timedOut = startDeadline != 0 && !finished && SystemClock.elapsedRealtime() >= startDeadline;
        if (timedOut) {
            lastTimedOut = true;
            reportError(stopping ? "SERVER_STOP_TIMEOUT" : "SERVER_START_TIMEOUT", details);
        }
        if (finished) lastTimedOut = false;
        if (finished || timedOut) startDeadline = 0;
        if (finished && stopping) {
            stopRelayVpn();
            if (maintenanceRequested) {
                dispatchMaintenance();
                return;
            }
            if (restartStackAfterStop) {
                restartStackAfterStop = false;
                dispatchStack(false, false);
                return;
            }
        }
        if (timedOut) restartStackAfterStop = false;
        if (updatePhase == Phase.STOPPING && (finished || timedOut)) {
            if (timedOut) finishRuntimeUpdate(false, "Server stop timed out");
            else dispatchRuntimeUpdate();
            return;
        }
        if (updatePhase == Phase.INSTALLING) {
            render();
            return;
        }
        refreshServerButton();
        advancePlay();
    }

    private void syncPlayers() {
        final String password = runtimeState.databasePassword;
        if (password == null) return;
        playerSyncing = true;
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            PlayerAccounts.Listing listing = null;
            String failure = null;
            try {
                listing = PlayerAccounts.list(password, false);
            } catch (IOException | RuntimeException error) {
                failure = String.valueOf(error.getMessage());
            } finally {
                PlayerAccounts.Listing shown = listing;
                String problem = failure;
                postIfActive(() -> {
                    playerSyncing = false;
                    if (shown == null) {
                        playerSynced = false;
                        playStep = 0;
                        reportError("ACCOUNT_SYNC", problem);
                        refreshWizard();
                        return;
                    }
                    showAccounts(shown);
                    advancePlay();
                });
            }
        });
    }

    private void showAccounts(PlayerAccounts.Listing accounts) {
        playerSynced = true;
        playerNames.clear();
        playerLabels.clear();
        playerNames.addAll(accounts.users);
        for (int position = 0; position < accounts.users.size(); position++) {
            playerLabels.add(PlayerAccounts.label(accounts, position,
                getString(R.string.account_label), getString(R.string.account_label_last)));
        }
        playerCurrent = accounts.current;
        render();
    }

    private void selectPlayer(String username) {
        selectPlayer(username, false);
    }

    private void selectPlayer(String username, boolean newlyCreated) {
        String password = runtimeState.databasePassword;
        if (accountChanging || playerSyncing || password == null || runtimeState.mode != RuntimeState.Mode.LOCAL) return;
        accountChanging = true;
        render();
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            try {
                PlayerAccounts.select(username, password);
                postIfActive(() -> {
                    accountChanging = false;
                    playerCurrent = username;
                    record("Account selected");
                    syncPlayers();
                });
            } catch (IOException error) {
                postIfActive(() -> {
                    accountChanging = false;
                    playStep = 0;
                    if (newlyCreated) notice = getString(R.string.account_created_select);
                    else reportError("ACCOUNT_SELECT", String.valueOf(error.getMessage()));
                    syncPlayers();
                });
            }
        });
    }

    private void showAddAccountDialog() {
        EditText username = accountField(getString(R.string.account_username));
        showDialog(getString(R.string.account_add_title), username, getString(R.string.account_add_action), () -> {
            String name = username.getText().toString();
            if (!PlayerAccounts.validName(name)) {
                username.setError(getString(R.string.account_invalid_name));
                return false;
            }
            addAccount(name.trim());
            return true;
        }, true, pal.ink);
    }

    private EditText accountField(String hint) {
        EditText field = new EditText(this);
        field.setHint(hint);
        field.setHintTextColor(pal.sub);
        field.setTextColor(pal.ink);
        field.setTextSize(16);
        field.setSingleLine(true);
        field.setInputType(InputType.TYPE_CLASS_TEXT);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(Widgets.MATCH, Widgets.WRAP);
        params.topMargin = w.dp(12);
        field.setLayoutParams(params);
        return field;
    }

    private void addAccount(String username) {
        if (accountChanging || playerSyncing || runtimeState.mode != RuntimeState.Mode.LOCAL) return;
        Intent result = new Intent(ACCOUNT_CREATE_ACTION).putExtra("username", username);
        long expires = SystemClock.elapsedRealtime() + ACCOUNT_CREATE_TIMEOUT_MS;
        getSharedPreferences("account-operation", MODE_PRIVATE).edit().putLong("createExpires", expires).commit();
        accountChanging = runSetupCommand(new String[] {"account-create", username}, result);
        if (accountChanging) {
            ui.postAtTime(accountCreateTimeout, SystemClock.uptimeMillis() + ACCOUNT_CREATE_TIMEOUT_MS);
        } else {
            finishAccountCreate();
            reportError("ACCOUNT_ADD", "Could not request account creation from Termux");
        }
    }

    private void finishAccountCreate() {
        accountChanging = false;
        ui.removeCallbacks(accountCreateTimeout);
        getSharedPreferences("account-operation", MODE_PRIVATE).edit().remove("createExpires").apply();
        TermuxResultReceiver.clear(this, ACCOUNT_CREATE_ACTION);
    }

    private void restoreAccountCreation() {
        long expires = getSharedPreferences("account-operation", MODE_PRIVATE).getLong("createExpires", 0);
        if (expires == 0 || accountChanging) return;
        accountChanging = true;
        ui.postDelayed(accountCreateTimeout, Math.min(ACCOUNT_CREATE_TIMEOUT_MS,
            Math.max(0, expires - SystemClock.elapsedRealtime())));
    }

    private void confirmDeleteAccount(String username, String label) {
        showDialog(getString(R.string.account_delete_title), getString(R.string.account_delete_body, label),
            getString(R.string.un_delete), () -> deleteAccount(username), true);
    }

    private boolean accountMaintenanceAttempted;

    private void deleteAccount(String username) {
        requestMaintenance(username);
    }

    private void requestMaintenance(String username) {
        if (accountChanging || playerSyncing || maintenanceRequested || startDeadline != 0 || updatePhase != Phase.IDLE
            || !runtimeStatusInstalled || onlineServices < 0) return;
        maintenanceDelete = username;
        maintenanceRequested = true;
        accountMaintenanceAttempted = true;
        maintenanceDeadline = SystemClock.elapsedRealtime() + 2 * START_TIMEOUT_MS;
        if (onlineServices == 0) dispatchMaintenance();
        else dispatchStack(true, false);
    }

    private void dispatchMaintenance() {
        if (!runSetupCommand(new String[] {"maintenance"}, null)) {
            maintenanceRequested = false;
            reportError("ACCOUNT_DELETE", "Could not start database maintenance");
        } else {
            checkServices();
        }
    }

    private void runAccountMaintenance() {
        boolean automaticRecovery = runtimeState.mode == RuntimeState.Mode.RECOVERY;
        String username = automaticRecovery ? null : maintenanceDelete;
        String password = runtimeState.databasePassword;
        if (password == null) return;
        maintenanceDelete = null;
        maintenanceRequested = false;
        accountChanging = accountDeleting = true;
        if (automaticRecovery && startDeadline != 0) startDeadline = SystemClock.elapsedRealtime() + 900_000L;
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            PlayerAccounts.Listing listing = null;
            Exception failure = null;
            try {
                if (username != null) PlayerAccounts.delete(username, password);
                listing = PlayerAccounts.list(password, true);
            } catch (IOException | RuntimeException error) {
                failure = error;
            }
            PlayerAccounts.Listing shown = listing;
            Exception problem = failure;
            // The stop request must reach Termux even if the activity was replaced.
            runSetupCommand(new String[] {automaticRecovery && problem == null ? "account-recovered" : "stop"}, null);
            postIfActive(() -> {
                runtimeState = RuntimeState.read("");
                accountDeleting = accountChanging = false;
                if (shown != null) showAccounts(shown);
                if (problem instanceof PlayerAccounts.Refused
                    && ((PlayerAccounts.Refused) problem).reason == PlayerAccounts.Refused.PENDING) {
                    Toast.makeText(this, R.string.account_delete_pending, Toast.LENGTH_LONG).show();
                } else if (problem != null) {
                    reportError("ACCOUNT_DELETE", String.valueOf(problem.getMessage()));
                }
                checkServices();
            });
        });
    }

    private void refreshServerButton() {
        refreshWizard();
    }

    private void refreshVpnButton() {
        String failure = GameProxyVpnService.takeError();
        if (playStep != 2 || GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()))) {
            vpnStartDeadline = 0;
        } else if (failure == null && vpnStartDeadline != 0 && SystemClock.elapsedRealtime() >= vpnStartDeadline) {
            failure = "RELAY_START_TIMEOUT";
        }
        if (failure != null) {
            vpnStartDeadline = 0;
            playStep = RuntimeState.playStepAfterVpnFailure(playStep);
            reportError("RELAY", failure);
            refreshWizard();
        }
        boolean connected = GameProxyVpnService.isConnected();
        if (vpnConnected != connected) record(connected ? "Relay connected" : "Relay stopped");
        vpnConnected = connected;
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

    private void showAvailableUpdate() {
        String tag = getSharedPreferences("app-update", MODE_PRIVATE).getString("availableTag", null);
        String version = UpdateChecker.versionOfTag(tag);
        boolean newer = version != null && UpdateChecker.compare(version, currentVersion()) > 0;
        availableTag = newer ? tag : null;
        render();
    }

    private void checkAppUpdate() {
        long now = SystemClock.elapsedRealtime();
        if (updateChecking || (lastUpdateCheckAt != 0 && now - lastUpdateCheckAt < UPDATE_CHECK_INTERVAL_MS)) return;
        lastUpdateCheckAt = now;
        updateChecking = true;
        if (screen == Screen.SETTINGS) render();
        SharedPreferences preferences = getSharedPreferences("app-update", MODE_PRIVATE);
        String repository = getString(R.string.update_repository);
        String current = currentVersion();
        executeIfActive(updateExecutor, () -> {
            try {
                String tag = AppUpdater.check(repository, current);
                preferences.edit().putString("availableTag", tag).putLong("lastSuccess", System.currentTimeMillis()).apply();
                postIfActive(() -> {
                    updateChecking = false;
                    updateChecked = true;
                    updateCheckFailed = false;
                    showAvailableUpdate();
                });
            } catch (Exception exception) {
                postIfActive(() -> {
                    updateChecking = false;
                    updateCheckFailed = true;
                    record("Update check failed: " + exception.getClass().getSimpleName());
                    if (screen == Screen.SETTINGS) render();
                });
            }
        });
    }

    private UpdateChecker.ServerBuild cachedServerBuild() {
        SharedPreferences state = getSharedPreferences("server-update", MODE_PRIVATE);
        if (!getString(R.string.update_repository).equals(state.getString("repository", ""))) return null;
        return UpdateChecker.ServerBuild.from(state.getString("commit", ""), state.getString("sha256", ""));
    }

    private void cacheServerBuild(UpdateChecker.ServerBuild build) {
        SharedPreferences.Editor state = getSharedPreferences("server-update", MODE_PRIVATE).edit()
            .putString("repository", getString(R.string.update_repository));
        if (build == null) state.remove("commit").remove("sha256");
        else state.putString("commit", build.commit).putString("sha256", build.sha256);
        state.apply();
    }

    private void checkServerUpdate() {
        if (serverUpdateChecking) return;
        serverUpdateChecking = true;
        String repository = getString(R.string.update_repository);
        executeIfActive(updateExecutor, () -> {
            try {
                UpdateChecker.ServerBuild build = AppUpdater.checkServer(repository);
                cacheServerBuild(build);
                postIfActive(() -> {
                    serverUpdateChecking = false;
                    if (screen == Screen.MAIN || screen == Screen.SETTINGS) render();
                });
            } catch (Exception error) {
                postIfActive(() -> {
                    serverUpdateChecking = false;
                    record("Server update check failed: " + error.getClass().getSimpleName());
                });
            }
        });
    }

    private void selectRuntimeUpdate() {
        if (runtimeMetadataChecking) return;
        runtimeMetadataChecking = true;
        render();
        String repository = getString(R.string.update_repository);
        String installed = getSharedPreferences("setup", MODE_PRIVATE).getString("serverRevision", "");
        UpdateChecker.ServerBuild cached = cachedServerBuild();
        executeIfActive(updateExecutor, () -> {
            UpdateChecker.ServerBuild choice;
            try {
                choice = AppUpdater.checkServer(repository);
                cacheServerBuild(choice);
            } catch (Exception error) {
                choice = installed.isEmpty() || (cached != null && installed.equals(cached.commit)) ? cached : null;
                record("Server update metadata unavailable: " + error.getClass().getSimpleName());
            }
            if (!installed.isEmpty() && choice == null && cached != null && installed.equals(cached.commit)) choice = cached;
            if (!installed.isEmpty() && choice == null) {
                postIfActive(() -> {
                    runtimeMetadataChecking = false;
                    reportError("UPDATE_FAILED", getString(R.string.server_update_unavailable));
                });
                return;
            }
            UpdateChecker.ServerBuild selected = choice;
            postIfActive(() -> {
                runtimeMetadataChecking = false;
                if (updatePhase != Phase.IDLE || startDeadline != 0 || unBusy != 0 || maintenanceRequested || accountChanging) return;
                selectedServerBuild = selected;
                updatePhase = Phase.CHECKING_SERVICES;
                installPhase = -1;
                updateFraction = -1f;
                updateStage = -1;
                updateInStage = -1f;
                notice = null;
                errorText = null;
                refreshServerButton();
                checkServices();
            });
        });
    }

    private void installAppUpdate() {
        String tag = availableTag;
        if (tag == null || appUpdating) return;
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install, Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        appUpdating = true;
        appFraction = -1f;
        render();
        String repository = getString(R.string.update_repository);
        executeIfActive(updateExecutor, () -> {
            try {
                int[] shownPercent = {-2};
                File apk = AppUpdater.download(this, repository, tag, (done, total) -> {
                    int percent = total > 0 ? (int) (done * 100 / total) : -1;
                    if (percent == shownPercent[0]) return;
                    shownPercent[0] = percent;
                    postIfActive(() -> {
                        appFraction = percent < 0 ? -1f : percent / 100f;
                        if (appProgress != null) appProgress.set("app", appFraction);
                    });
                });
                PendingIntent result = PendingIntent.getBroadcast(this, 0, new Intent(this, InstallResultReceiver.class),
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
                AppUpdater.install(this, apk, result);
                record("Update " + tag + " handed to the installer");
            } catch (Exception exception) {
                postIfActive(() -> reportError("APP_UPDATE", exception.getClass().getSimpleName() + ": " + exception.getMessage()));
            }
            postIfActive(() -> {
                appUpdating = false;
                showAvailableUpdate();
            });
        });
    }

    private void refreshWizard() {
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        SetupFlow.State current = new SetupFlow.State();
        current.termuxInstalled = installed(TERMUX_PACKAGE);
        current.termuxPermission = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
        current.termuxReady = termuxStatusReady;
        current.bootstrapOpened = setup.getBoolean("bootstrapOpened", false);
        current.runtimeInstalled = termuxStatusReady && runtimeStatusInstalled;
        current.clientInstalled = installed(clientPackage(selectedRegion()));
        SetupFlow.State base = new SetupFlow.State();
        base.termuxInstalled = current.termuxInstalled;
        base.termuxPermission = current.termuxPermission;
        base.termuxReady = current.termuxReady;
        base.bootstrapOpened = current.bootstrapOpened;
        base.runtimeInstalled = current.runtimeInstalled;
        base.clientInstalled = current.clientInstalled;
        wizardBase = SetupFlow.next(base);
        current.busy = updatePhase != Phase.IDLE || startDeadline != 0;
        current.playing = playStep != 0;
        wizardStep = SetupFlow.next(current);
        boolean pending = SetupFlow.setupPending(current) && !setup.getBoolean("setupSkipped", false);
        boolean noClient = wizardBase == SetupFlow.Step.NO_CLIENT && !noClientDismissed && playStep == 0;
        fullScreenWizard = pending || noClient || setupFinished;
        if (dependencyBusy) wizardStep = SetupFlow.Step.BUSY;
        render();
    }

    private void checkTermuxStatus() {
        if (!installed(TERMUX_PACKAGE) || packageDisabled(TERMUX_PACKAGE)
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) return;
        runTermuxCommand(TermuxCommands.status(), new Intent(STATUS_ACTION));
    }

    private void queryRuntimeState() {
        if (!runTermuxCommand(TermuxCommands.state(), new Intent(RUNTIME_STATE_ACTION)))
            TermuxResultReceiver.clear(this, RUNTIME_STATE_ACTION);
    }

    private boolean runSetupCommand(String[] args, Intent result) {
        return runTermuxCommand(TermuxCommands.setup(args), result);
    }

    private boolean runTermuxCommand(String[] args, Intent result) {
        return TermuxCommands.run(this, args, result);
    }

    private void installDependency(Dependencies.Kind kind) {
        if (dependencyBusy) return;
        String deviceIssue = Dependencies.deviceIssue(android.os.Build.SUPPORTED_ABIS, getCacheDir().getUsableSpace(), kind);
        if (deviceIssue != null) {
            Toast.makeText(this, deviceIssue, Toast.LENGTH_LONG).show();
            return;
        }
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install, Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        dependencyBusy = true;
        dependencyStatus = getString(R.string.downloading_dep, kind.title);
        dependencyFraction = -1f;
        refreshWizard();
        executeIfActive(updateExecutor, () -> {
            try {
                long[] shownStep = {-2};
                File apk = AppUpdater.downloadDependency(this, kind, (done, total) -> {
                    long step = total > 0 ? done * 100 / total : done >> 20;
                    if (step == shownStep[0]) return;
                    shownStep[0] = step;
                    postIfActive(() -> {
                        dependencyStatus = getString(R.string.downloading_dep_mb, kind.title, done >> 20);
                        dependencyFraction = total > 0 ? (float) done / total : -1f;
                        if (dependencyProgress != null) dependencyProgress.set("dependency", dependencyFraction);
                        if (dependencyButton != null) dependencyButton.setText(dependencyStatus);
                    });
                });
                PendingIntent result = PendingIntent.getBroadcast(this, 0, new Intent(this, InstallResultReceiver.class),
                    PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
                AppUpdater.install(this, apk, kind.packageName, result);
                record(kind.title + " handed to the installer");
            } catch (Exception exception) {
                postIfActive(() -> {
                    reportError("DEPENDENCY", kind.title + ": " + exception.getClass().getSimpleName());
                    Toast.makeText(this, getString(R.string.download_failed, kind.title), Toast.LENGTH_LONG).show();
                    startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(kind.releasesPage())));
                });
            }
            postIfActive(() -> {
                dependencyBusy = false;
                refreshWizard();
            });
        });
    }

    private void copyBootstrap() {
        ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        clipboard.setPrimaryClip(ClipData.newPlainText("Termux command", SetupFlow.BOOTSTRAP_COMMAND));
        getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("bootstrapOpened", true).apply();
        Toast.makeText(this, R.string.copied_paste, Toast.LENGTH_LONG).show();
        Intent termux = getPackageManager().getLaunchIntentForPackage(TERMUX_PACKAGE);
        if (termux != null) startActivity(termux);
        refreshWizard();
    }

    private void onWizard() {
        switch (wizardStep) {
            case TERMUX_MISSING:
                installDependency(Dependencies.Kind.TERMUX);
                break;
            case TERMUX_PERMISSION:
                requestTermuxPermissionWithFallback();
                break;
            case TERMUX_BOOTSTRAP:
                copyBootstrap();
                break;
            case TERMUX_CONFIRM:
            case RUNTIME:
                setupFailed = false;
                errorText = null;
                requestRuntimeUpdate();
                break;
            case NO_CLIENT:
                refreshWizard();
                break;
            case PLAY:
            case CANCEL:
                togglePlay();
                break;
            default:
                break;
        }
    }

    private void togglePlay() {
        if (playStep != 0) {
            playStep = 0;
            refreshWizard();
            return;
        }
        if (updatePhase != Phase.IDLE || startDeadline != 0 || accountDeleting || maintenanceRequested || accountChanging) return;
        if (onlineServices < 0 || lastServiceCheckAt == 0 || SystemClock.elapsedRealtime() - lastServiceCheckAt >= IDLE_PROBE_INTERVAL_MS) {
            checkServices();
            return;
        }
        if (!servicesReady() && customServer() && customAddress() == null) {
            errorText = getString(R.string.public_address_invalid);
            render();
            return;
        }
        playStep = 1;
        playSawStart = false;
        errorText = null;
        if (!servicesReady()) runTermuxStack(false);
        if (serviceUp[0] && !playerSynced && !playerSyncing && !accountChanging) syncPlayers();
        refreshWizard();
        advancePlay();
    }

    private void advancePlay() {
        if (playStep == 0 || updatePhase != Phase.IDLE) return;
        if (lastServiceCheckAt == 0 || SystemClock.elapsedRealtime() - lastServiceCheckAt >= IDLE_PROBE_INTERVAL_MS) {
            checkServices();
            return;
        }
        if (playStep == 2 && !servicesReady()) {
            playStep = 0;
            refreshWizard();
            return;
        }
        if (startDeadline != 0) {
            playSawStart = true;
            return;
        }
        if (accountChanging || playerSyncing) return;
        if (playStep == 1) {
            if (servicesReady()) {
                if (!playerReady()) return;
                playStep = 2;
                if (!GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()))) {
                    prepareVpn();
                    return;
                }
            } else if (playSawStart) {
                playStep = 0;
                refreshWizard();
                return;
            } else {
                return;
            }
        }
        if (playStep == 2 && playerReady() && GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()))) {
            playStep = 0;
            launchGame();
            refreshWizard();
        }
    }

    private void launchGame() {
        String gamePackage = clientPackage(selectedRegion());
        boolean enabled = getSharedPreferences("client-mods", MODE_PRIVATE).getBoolean("gate", false);
        SharedPreferences gateState = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        String applied = gateState.getString(gamePackage, "off|");
        android.content.pm.PackageInfo info;
        try { info = getPackageManager().getPackageInfo(gamePackage, 0); }
        catch (PackageManager.NameNotFoundException error) { reportError("MOD_CLIENT", getString(R.string.gate_mod_reapply)); return; }
        if (!ModSelection.gateMatches(applied, enabled, customServer(), customAddress(), gateState.getLong(gamePackage + ".version", -1), info.getLongVersionCode(), gateState.getLong(gamePackage + ".installed", -1), info.firstInstallTime)) {
            reportError("MOD_GATE", getString(R.string.gate_mod_reapply));
            return;
        }
        Intent launch = getPackageManager().getLaunchIntentForPackage(clientPackage(selectedRegion()));
        if (launch == null) {
            reportError("LAUNCH", "Game cannot be opened");
            return;
        }
        record("Launching game");
        startActivity(launch);
    }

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

    private boolean termuxReadyForCommand() {
        if (packageDisabled(TERMUX_PACKAGE)) {
            reportError("TERMUX_DISABLED", "Termux is disabled");
            return false;
        }
        if (!installed(TERMUX_PACKAGE)) {
            reportError("TERMUX_MISSING", "Termux not installed");
            return false;
        }
        return true;
    }

    private void runTermuxStack(boolean stopRequested) {
        if (startDeadline != 0 || accountDeleting || maintenanceRequested || accountChanging) return;
        if (!stopRequested && "legacy".equals(getSharedPreferences("setup", MODE_PRIVATE).getString("runtimeVersion", ""))) {
            playStep = 0;
            requestRuntimeUpdate();
            return;
        }
        if (!stopRequested && customServer() && customAddress() == null) {
            errorText = getString(R.string.public_address_invalid);
            render();
            return;
        }
        boolean replace = !stopRequested && onlineServices > 0 && !servicesReady() && !remoteStopped();
        dispatchStack(stopRequested || replace, replace);
    }

    private void dispatchStack(boolean stopRequested, boolean restart) {
        if (!termuxReadyForCommand()) return;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION},
                stopRequested && !restart ? TERMUX_STOP_PERMISSION_REQUEST : TERMUX_PERMISSION_REQUEST);
            return;
        }
        String target = customAddress();
        if (!stopRequested && customServer() && target == null) {
            errorText = getString(R.string.public_address_invalid);
            playStep = 0;
            render();
            return;
        }
        String[] args = stopRequested ? new String[] {"stop"}
            : customServer() ? new String[] {"relay-only", target}
            : new String[] {"start"};
        if (!runSetupCommand(args, stopRequested ? null : new Intent(STACK_START_ACTION))) {
            reportError("TERMUX_SERVICE", "Termux service not found");
            return;
        }
        restartStackAfterStop = restart;
        startDeadline = SystemClock.elapsedRealtime() + START_TIMEOUT_MS;
        stopping = stopRequested;
        stoppingRemote = stopRequested && runtimeState.mode == RuntimeState.Mode.REMOTE;
        if (stopping) stopRelayVpn();
        lastTimedOut = false;
        record(stopping ? "Server stop requested" : "Server start requested");
        refreshServerButton();
        checkServices();
    }

    private void requestRuntimeUpdate() {
        if (updatePhase != Phase.IDLE || startDeadline != 0 || unBusy != 0 || maintenanceRequested || accountChanging) return;
        if (!termuxReadyForCommand()) return;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_UPDATE_PERMISSION_REQUEST);
            return;
        }
        if (savedLogFolder() == null && !progressFolderAsked) {
            // The update's progress is read from the shared Download folder, which only a granted folder lets the launcher see.
            progressFolderAsked = true;
            Toast.makeText(this, R.string.select_progress_folder, Toast.LENGTH_LONG).show();
            Intent choose = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
            choose.putExtra(Intent.EXTRA_LOCAL_ONLY, true);
            choose.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            startActivityForResult(choose, PROGRESS_FOLDER_REQUEST);
            return;
        }
        selectRuntimeUpdate();
    }

    private void dispatchRuntimeUpdate() {
        String repository = getString(R.string.update_repository);
        String tag = UpdateChecker.TAG_PREFIX + currentVersion();
        String[] arguments;
        try (InputStream script = getAssets().open("update-runtime.sh")) {
            arguments = runtimeUpdate.prepare(script, repository, tag, selectedServerBuild);
        } catch (IOException exception) {
            updatePhase = Phase.INSTALLING;
            finishRuntimeUpdate(false, exception.getMessage());
            return;
        }
        updatePhase = Phase.INSTALLING;
        startDeadline = 0;
        updateDetail = getString(R.string.updating_runtime_to, currentVersion());
        updateStartedAt = SystemClock.elapsedRealtime();
        updateStatusProbeAt = 0;
        ui.removeCallbacks(updateProgressPoll);
        ui.postDelayed(updateProgressPoll, 2000);
        refreshServerButton();
        if (!runTermuxCommand(arguments, new Intent(UPDATE_ACTION)))
            finishRuntimeUpdate(false, "Termux service not found");
    }

    private void queryUpdateStatus() {
        String operation = runtimeUpdate.operation();
        if (!operation.isEmpty()) runTermuxCommand(runtimeUpdate.statusCommand(),
            new Intent(UPDATE_STATUS_ACTION).putExtra("operation", operation));
    }

    private void finishRuntimeUpdate(boolean success, String detail) {
        boolean wasWizard = fullScreenWizard;
        String installedRevision = runtimeUpdate.serverRevision();
        updatePhase = Phase.IDLE;
        runtimeUpdate.finish();
        TermuxResultReceiver.clear(this, UPDATE_ACTION);
        TermuxResultReceiver.clear(this, UPDATE_STATUS_ACTION);
        startDeadline = 0;
        ui.removeCallbacks(updateProgressPoll);
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        if (success) {
            setup.edit().putBoolean("termuxReady", true).putBoolean("runtimeInstalled", true)
                .putString("runtimeVersion", currentVersion()).putString("serverRevision", installedRevision).apply();
            termuxStatusReady = runtimeStatusInstalled = true;
            setupFailed = false;
            setupFinished = wasWizard;
            errorText = null;
            notice = getString(R.string.runtime_updated);
            record("Runtime update completed");
        } else {
            if (!setup.getBoolean("termuxReady", false)) setup.edit().putBoolean("bootstrapOpened", false).apply();
            setupFailed = wasWizard;
        }
        if (!success) reportError("UPDATE_FAILED", detail + " · Export Logs");
        checkTermuxStatus();
        refreshServerButton();
        if (ModSelection.restartAfterRuntimeUpdate(success)) runTermuxStack(false);
        else if (success) checkServices();
    }

    private void runTermuxMods(ModSelection selection) {
        if (modBusy) return;
        boolean restoring = selection.restoring();
        RegionProfile region = selectedRegion();
        String gamePackage = clientPackage(region);
        if (!installed(gamePackage)) {
            reportError("MOD_CLIENT", region.name + " client not installed");
            return;
        }
        if (!termuxReadyForCommand()) return;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            pendingModSelection = selection;
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_MOD_PERMISSION_REQUEST);
            return;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", selection.setupArguments(SETUP_PATH, gamePackage));
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop MODs");
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_DESCRIPTION", "Builds and applies the selected client MODs.");
        try {
            android.content.pm.PackageInfo info = getPackageManager().getPackageInfo(gamePackage, 0);
            Intent result = new Intent("jp.cradle.link.MOD_RESULT").putExtra("modCommandPackage", gamePackage)
                .putExtra("modCommandGateState", selection.gateState()).putExtra("modCommandVersion", info.getLongVersionCode())
                .putExtra("modCommandInstallTime", info.firstInstallTime).putExtra("modRestoring", restoring);
            if (!getSharedPreferences("gate-mod-state", MODE_PRIVATE).edit().putString(gamePackage, "pending").commit()) {
                reportError("MOD_GATE", getString(R.string.gate_mod_reapply));
                return;
            }
            command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
            if (startForegroundService(command) == null) {
                reportError("TERMUX_SERVICE", "Termux service not found");
                return;
            }
            modBusy = true;
            modRestoring = restoring;
            errorText = null;
            modLabelRes = restoring ? R.string.restoring : R.string.building;
            record("Client MOD command requested");
            render();
        } catch (SecurityException exception) {
            reportError("TERMUX_PERMISSION", exception.getClass().getSimpleName());
        } catch (IllegalStateException exception) {
            reportError("TERMUX_START_BLOCKED", exception.getClass().getSimpleName());
        } catch (PackageManager.NameNotFoundException exception) {
            reportError("MOD_CLIENT", exception.getClass().getSimpleName());
        }
    }

    private void openAppSettings(String packageName) {
        Intent settings = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:" + packageName));
        startActivity(settings);
    }

    private void launchShizuku() {
        Intent launch = getPackageManager().getLaunchIntentForPackage(Dependencies.Kind.SHIZUKU.packageName);
        if (launch == null) return;
        shizukuRecheck = true;
        startActivity(launch);
    }

    private void requestTermuxPermissionWithFallback() {
        if (termuxPermissionRequested && !shouldShowRequestPermissionRationale(TERMUX_RUN_PERMISSION)) {
            openAppSettings(getPackageName());
            return;
        }
        termuxPermissionRequested = true;
        requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, WIZARD_PERMISSION_REQUEST);
    }

    private void showShizukuDialog() {
        boolean stopped = Boolean.FALSE.equals(shizukuRunning);
        showDialog("Shizuku", getString(stopped ? R.string.shizuku_dialog_stopped : R.string.shizuku_dialog_unknown), getString(R.string.shizuku_open), this::launchShizuku, true);
    }

    /** Asks Termux whether Shizuku's service is up; the answer arrives as SHIZUKU_ACTION. Silent when it cannot ask. */
    private void checkShizuku() {
        boolean inFlight = shizukuChecking && SystemClock.elapsedRealtime() - shizukuCheckedAt < SHIZUKU_CHECK_TIMEOUT_MS;
        if (inFlight || modBusy || !installed(Dependencies.Kind.SHIZUKU.packageName)) return;
        // Nothing can ask Termux: show no state rather than a "checking" label that never ends.
        if (!installed(TERMUX_PACKAGE) || packageDisabled(TERMUX_PACKAGE)
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            shizukuChecking = false;
            shizukuRunning = null;
            boolean ask = shizukuPrompt;
            shizukuPrompt = false;
            if (screen == Screen.MOD) render();
            if (ask && screen == Screen.MOD && visible) showShizukuDialog();
            return;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", new String[] {SETUP_PATH, "shizuku-status"});
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop Shizuku check");
        Intent result = new Intent();
        result.setAction(SHIZUKU_ACTION);
        long operationId = SystemClock.elapsedRealtimeNanos();
        result.putExtra("operationId", operationId);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
        try {
            if (startForegroundService(command) == null) return;
            shizukuChecking = true;
            shizukuCheckedAt = SystemClock.elapsedRealtime();
            shizukuOperationId = operationId;
            shizukuRunning = null;
            ui.postDelayed(() -> {
                if (shizukuChecking && shizukuOperationId == operationId) {
                    shizukuChecking = false;
                    shizukuRunning = null;
                    if (screen == Screen.MOD) render();
                }
            }, SHIZUKU_CHECK_TIMEOUT_MS);
            if (screen == Screen.MOD) render();
        } catch (RuntimeException ignored) {
            // Not being able to ask is not an error: the MOD button still reports a stopped Shizuku when it is pressed.
        }
    }

    private boolean termuxScript(String script, int step) {
        if (!termuxReadyForCommand()) return false;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            reportError("TERMUX_PERMISSION", "Permission not granted");
            return false;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", new String[] {"-c", script});
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop uninstall");
        Intent result = new Intent();
        result.setAction(UNINSTALL_ACTION);
        result.putExtra("step", step);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
        try {
            if (startForegroundService(command) == null) {
                reportError("TERMUX_SERVICE", "Termux service not found");
                return false;
            }
            return true;
        } catch (SecurityException | IllegalStateException exception) {
            reportError("TERMUX_START_BLOCKED", exception.getClass().getSimpleName());
            return false;
        }
    }

    private void deleteServerData() {
        if (updatePhase != Phase.IDLE || unBusy != 0) return;
        errorText = null;
        String script = "command -v flock >/dev/null || pkg install -y util-linux || exit $?; "
            + "mkdir -p -- \"$HOME/.cache\" && exec 8>\"$HOME/.cache/infinite-loop-runtime.lock\" || exit $?; "
            + "flock -n 8 || { echo 'Another runtime operation is active.' >&2; exit 1; }; "
            + "root=\"${TERMUX__PREFIX:-${PREFIX:?}}/var/lib/proot-distro\"; "
            + "legacy=\"$root/installed-rootfs/infinite-loop\"; container=\"$root/containers/infinite-loop\"; "
            + "data=\"$HOME/.local/share/infinite-loop\"; logs=\"$HOME/.cache/infinite-loop-logs\"; "
            + "absent() { [[ ! -e $1 && ! -L $1 ]]; }; "
            + "if ! absent \"$legacy\" || ! absent \"$container\"; then proot-distro remove infinite-loop || exit $?; fi; "
            + "absent \"$legacy\" && absent \"$container\" || { echo 'Container data still exists.' >&2; exit 1; }; "
            + "rm -rf -- \"$data\" \"$logs\" || exit $?; "
            + "absent \"$data\" && absent \"$logs\" || { echo 'Local data still exists.' >&2; exit 1; }; "
            + "printf '%s\\n' server-data-absent";
        if (termuxScript(script, 3)) {
            unBusy = 3;
            record("Server data deletion requested");
            render();
        }
    }

    private void deleteSharedFiles() {
        errorText = null;
        if (termuxScript("rm -rf /sdcard/Download/InfiniteLoop", 4)) {
            unBusy = 4;
            record("Shared files deletion requested");
            render();
        }
    }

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

    void handleTermuxResult(Intent intent) {
        if (intent == null) return;
        if (STACK_START_ACTION.equals(intent.getAction())) {
            if (RuntimeState.startEndedDuringStartup(startDeadline != 0, stopping)) {
                startDeadline = 0;
                lastTimedOut = true;
                restartStackAfterStop = false;
                playStep = 0;
                reportError("SERVER_START_FAILED", getString(R.string.st_failed));
                checkServices();
            }
            return;
        }
        if (RUNTIME_STATE_ACTION.equals(intent.getAction())) {
            Bundle result = intent.getBundleExtra("result");
            if (result != null && result.getInt("exitCode", -1) == 0)
                runtimeState = RuntimeState.read(result.getString("stdout", ""));
            if (serviceUp[0] && !accountChanging && (runtimeState.mode == RuntimeState.Mode.RECOVERY
                || maintenanceRequested && runtimeState.mode == RuntimeState.Mode.MAINTENANCE))
                runAccountMaintenance();
            return;
        }
        if (ACCOUNT_CREATE_ACTION.equals(intent.getAction())) {
            finishAccountCreate();
            Bundle result = intent.getBundleExtra("result");
            int code = result == null ? -1 : result.getInt("exitCode", -1);
            if (code == 0 && runtimeState.databasePassword != null) selectPlayer(intent.getStringExtra("username"), true);
            else if (code == 0) {
                notice = getString(R.string.account_created_select);
                playerSynced = false;
                checkServices();
                render();
            }
            else if (code == 3) Toast.makeText(this, R.string.account_name_taken, Toast.LENGTH_SHORT).show();
            else reportError("ACCOUNT_ADD", "Account could not be created");
            return;
        }
        if (STATUS_ACTION.equals(intent.getAction())) {
            Bundle result = intent.getBundleExtra("result");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
            String output = success ? result.getString("stdout", "").trim() : "";
            try {
                org.json.JSONObject status = new org.json.JSONObject(output);
                termuxStatusReady = true;
                runtimeStatusInstalled = status.getBoolean("installed");
                SharedPreferences.Editor setup = getSharedPreferences("setup", MODE_PRIVATE).edit();
                setup.putBoolean("termuxReady", true).putBoolean("runtimeInstalled", runtimeStatusInstalled);
                String version = status.optString("version");
                if (runtimeStatusInstalled && !version.isEmpty())
                    setup.putString("runtimeVersion", version);
                else if (!runtimeStatusInstalled) setup.remove("runtimeVersion");
                String revision = status.optString("serverRevision", "");
                if (runtimeStatusInstalled && revision.matches("[0-9a-f]{40}")) setup.putString("serverRevision", revision);
                else setup.remove("serverRevision");
                setup.apply();
            } catch (org.json.JSONException ignored) { }
            refreshWizard();
            return;
        }
        if (UPDATE_STATUS_ACTION.equals(intent.getAction())) {
            if (updatePhase != Phase.INSTALLING || !runtimeUpdate.operation().equals(intent.getStringExtra("operation"))) return;
            Bundle result = intent.getBundleExtra("result");
            String status = result == null ? "" : result.getString("stdout", "").trim();
            if (!status.isEmpty()) finishRuntimeUpdate(status.equals("0"),
                status.equals("interrupted") ? "Runtime update interrupted" : "Runtime update exit " + status);
            return;
        }
        if (UPDATE_ACTION.equals(intent.getAction()) && updatePhase == Phase.INSTALLING) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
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
                    if (detail.length() > 400) detail = detail.substring(0, 160) + " … " + detail.substring(detail.length() - 200);
                }
            }
            if (collectingClientLog) {
                freshClientLog = success;
                finishClientLog(success ? "Client log collected" : "Client log failed: " + detail.replace("\n", " "));
            }
            intent.removeExtra("result");
            return;
        }
        if (SHIZUKU_ACTION.equals(intent.getAction())) {
            if (!shizukuChecking || intent.getLongExtra("operationId", 0) != shizukuOperationId) return;
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            shizukuChecking = false;
            if (result != null && result.getInt("exitCode", -1) == 0) {
                String answer = result.getString("stdout", "").trim();
                shizukuRunning = answer.equals("running") ? Boolean.TRUE : answer.equals("stopped") ? Boolean.FALSE : null;
                shizukuUnauthorized = answer.equals("unknown");
            } else {
                shizukuRunning = null;
                shizukuUnauthorized = false;
            }
            intent.removeExtra("result");
            boolean ask = shizukuPrompt && !Boolean.TRUE.equals(shizukuRunning);
            shizukuPrompt = false;
            if (screen == Screen.MOD) render();
            if (ask && screen == Screen.MOD && visible) showShizukuDialog();
            return;
        }
        if (UNINSTALL_ACTION.equals(intent.getAction())) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            int step = intent.getIntExtra("step", 0);
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK
                && (step != 3 || lastLines(result.getString("stdout", "").trim(), 1).equals("server-data-absent"));
            unBusy = 0;
            if (success) {
                if (step == 3) {
                    unDataDone = true;
                    getSharedPreferences("setup", MODE_PRIVATE).edit().remove("runtimeInstalled").remove("runtimeVersion").remove("serverRevision").apply();
                    playerNames.clear();
                    playerLabels.clear();
                    playerCurrent = "";
                } else if (step == 4) {
                    unFilesDone = true;
                    getPreferences(MODE_PRIVATE).edit().remove("serverLogFolder").apply();
                }
                record("Uninstall step " + step + " completed");
            } else {
                record("Uninstall step " + step + " failed: " + (result == null ? "no result" : termuxOutput(result)));
                errorText = getString(R.string.un_failed);
            }
            intent.removeExtra("result");
            render();
            return;
        }
        if (!"jp.cradle.link.MOD_RESULT".equals(intent.getAction())) return;
        intent.setAction(null);
        modBusy = false;
        Bundle result = intent.getBundleExtra("result");
        if (result == null) {
            modLabelRes = R.string.apply_mods;
            render();
            return;
        }
        int exitCode = result.getInt("exitCode", -1);
        int errorCode = result.getInt("err", Activity.RESULT_OK);
        String stderr = lastLines(termuxOutput(result), 3);
        String errorMessage = result.getString("errmsg", "").trim();
        if (exitCode == 0 && errorCode == Activity.RESULT_OK) {
            boolean committed = false;
            String modCommandPackage = intent.getStringExtra("modCommandPackage");
            String modCommandGateState = intent.getStringExtra("modCommandGateState");
            long modCommandVersion = intent.getLongExtra("modCommandVersion", -1);
            long modCommandInstallTime = intent.getLongExtra("modCommandInstallTime", -1);
            if (modCommandPackage != null && modCommandGateState != null) {
                try {
                    android.content.pm.PackageInfo info = getPackageManager().getPackageInfo(modCommandPackage, 0);
                    if (info.getLongVersionCode() == modCommandVersion && info.firstInstallTime == modCommandInstallTime)
                        committed = getSharedPreferences("gate-mod-state", MODE_PRIVATE).edit().putString(modCommandPackage, modCommandGateState)
                            .putLong(modCommandPackage + ".version", modCommandVersion).putLong(modCommandPackage + ".installed", modCommandInstallTime).commit();
                } catch (PackageManager.NameNotFoundException ignored) { }
            }
            if (!committed) {
                modLabelRes = R.string.apply_mods;
                reportError("MOD_GATE", getString(R.string.gate_mod_reapply));
                intent.removeExtra("result");
                return;
            }
            errorText = null;
            modLabelRes = R.string.applied_restart;
            if (intent.getBooleanExtra("modRestoring", false)) unModDone = true;
            record("Client MOD command completed");
            render();
        } else {
            modLabelRes = R.string.apply_mods;
            String detail = !stderr.isEmpty() ? stderr : (!errorMessage.isEmpty() ? errorMessage : "exit " + exitCode);
            // The whole tail, not the last line: that is always the "phase=... failed" trailer, and the reason is above it.
            reportError("MOD_APPLY", detail.length() > 2000 ? detail.substring(detail.length() - 2000) : detail);
        }
        intent.removeExtra("result");
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == WIZARD_PERMISSION_REQUEST) {
            checkTermuxStatus();
            if (screen == Screen.MOD) checkShizuku();
            refreshWizard();
            return;
        }
        boolean granted = grantResults.length == 1 && grantResults[0] == PackageManager.PERMISSION_GRANTED;
        if (requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) {
            if (granted) runTermuxStack(requestCode == TERMUX_STOP_PERMISSION_REQUEST);
            else reportError("TERMUX_PERMISSION", "Permission not granted");
        } else if (requestCode == TERMUX_UPDATE_PERMISSION_REQUEST) {
            if (granted) requestRuntimeUpdate();
            else reportError("TERMUX_PERMISSION", "Permission not granted");
        } else if (requestCode == TERMUX_MOD_PERMISSION_REQUEST) {
            ModSelection selection = pendingModSelection;
            pendingModSelection = null;
            if (granted && selection != null) runTermuxMods(selection);
            else reportError("TERMUX_PERMISSION", "Permission not granted");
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
            if (playStep == 2) startRelayVpn();
        } else if (requestCode == VPN_REQUEST) {
            record("Relay permission not granted");
            playStep = 0;
            refreshWizard();
        } else if (requestCode == PROGRESS_FOLDER_REQUEST) {
            Uri chosen = resultCode == RESULT_OK && data != null ? data.getData() : null;
            if (chosen != null) {
                try {
                    getContentResolver().takePersistableUriPermission(chosen, Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    getPreferences(MODE_PRIVATE).edit().putString("serverLogFolder", chosen.toString()).apply();
                } catch (SecurityException ignored) { }
            }
            // Updating goes on without the folder too: the bars then only show that it is working.
            requestRuntimeUpdate();
        } else if (requestCode == LOG_FOLDER_REQUEST) {
            logFolder = resultCode == RESULT_OK && data != null ? data.getData() : null;
            if (logFolder != null) {
                try {
                    getContentResolver().takePersistableUriPermission(logFolder, Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    getPreferences(MODE_PRIVATE).edit().putString("serverLogFolder", logFolder.toString()).apply();
                } catch (SecurityException ignored) { }
            }
            if (restoringExportCapture) exportAfterRestore = true;
            else buildZip();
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
        text.append("\nAndroid ").append(android.os.Build.VERSION.RELEASE)
            .append(" (API ").append(android.os.Build.VERSION.SDK_INT).append("), device ")
            .append(android.os.Build.MANUFACTURER).append(" ").append(android.os.Build.MODEL)
            .append(", ABI ").append(String.join(", ", android.os.Build.SUPPORTED_ABIS));
        text.append("\nTermux: ").append(packageDisabled(TERMUX_PACKAGE) ? "disabled" : installed(TERMUX_PACKAGE) ? "installed" : "missing")
            .append(", run permission ").append(checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED ? "granted" : "not granted");
        text.append("\nShizuku: ").append(installed(Dependencies.Kind.SHIZUKU.packageName) ? "installed" : "missing");
        text.append("\nREAD_LOGS (in-app client log): ")
            .append(checkSelfPermission("android.permission.READ_LOGS") == PackageManager.PERMISSION_GRANTED ? "granted" : "not granted");
        text.append("\nGame ").append(gamePackage).append(": ").append(installed(gamePackage) ? "installed" : "missing");
        try {
            android.content.pm.PackageInfo game = getPackageManager().getPackageInfo(gamePackage, 0);
            text.append(", version ").append(game.versionName).append(" (").append(game.getLongVersionCode()).append(")");
        } catch (PackageManager.NameNotFoundException ignored) { }
        text.append("\nLog folder: ").append(savedLogFolder() == null ? "not selected" : "selected");
        text.append("\nServices online: ").append(onlineServices < 0 ? "unknown" : onlineServices + "/" + SERVICE_PORTS.length);
        return text.toString();
    }

    private String localizedStep(String step) {
        String amount = ProgressSteps.downloadAmount(step);
        if (amount != null) return getString(R.string.progress_download, amount);
        int id = ProgressSteps.stringFor(step);
        return id == 0 ? step : getString(id);
    }

    private void record(String event) {
        synchronized (recentLog) {
            if (recentLog.size() >= 500) recentLog.removeFirst();
            recentLog.addLast(new Date() + "  " + event);
        }
    }

    private String recentLogSnapshot() {
        synchronized (recentLog) {
            return String.join("\n", recentLog);
        }
    }

    private void reportError(String code, String detail) {
        String shown = ErrorHints.display(code, detail);
        String shortDetail = shown != null && shown.length() > 400 ? "…" + shown.substring(shown.length() - 400) : shown;
        String message = code + " · " + shortDetail;
        record("ERROR " + code + " · " + shown);
        int hint = ErrorHints.messageFor(code, detail);
        errorText = hint == 0 ? message : getString(hint, ErrorHints.phase(detail)) + "\n(" + message + ")";
        render();
    }

    private void startExport() {
        if (exportPhase == 1 || collectingClientLog) return;
        exportPhase = 1;
        exportStep = 0;
        exportResult = null;
        render();
        collectClientLog();
    }

    private void collectClientLog() {
        String gamePackage = clientPackage(selectedRegion());
        inAppLogcat = null;
        freshClientLog = false;
        clientLogCaptureName = null;
        if (checkSelfPermission("android.permission.READ_LOGS") == PackageManager.PERMISSION_GRANTED) {
            collectingClientLog = true;
            executeIfActive(executor, () -> {
                byte[] collected = null;
                try {
                    java.util.LinkedHashSet<String> pids = new java.util.LinkedHashSet<>();
                    for (String name : new String[] {gamePackage, gamePackage + ":WebView", gamePackage + ":KrIndependent"}) {
                        Process lookup = new ProcessBuilder("pidof", name).start();
                        String found;
                        try (InputStream in = lookup.getInputStream()) {
                            found = new String(LogExport.tail(in, 256), StandardCharsets.UTF_8).trim();
                        }
                        if (lookup.waitFor() == 0 && !found.isEmpty())
                            pids.addAll(java.util.Arrays.asList(found.split("\\s+")));
                    }
                    if (pids.isEmpty()) throw new java.io.IOException("Game process not found");
                    java.io.ByteArrayOutputStream combined = new java.io.ByteArrayOutputStream();
                    int count = 0;
                    for (String pid : pids) {
                        if (!pid.matches("[0-9]+") || count++ >= 8) continue;
                        Process process = new ProcessBuilder("logcat", "-d", "-v", "threadtime", "--pid=" + pid, "-t", "20000").redirectErrorStream(true).start();
                        byte[] part;
                        try (InputStream in = process.getInputStream()) {
                            part = LogExport.filterLogcat(new String(LogExport.tailCompleteLines(in, LogExport.MAX_BYTES / 2), StandardCharsets.UTF_8), pid);
                        }
                        int status = process.waitFor();
                        process.destroy();
                        if (status == 0 && part.length > 0) {
                            combined.write(("\n=== logcat pid " + pid + " ===\n").getBytes(StandardCharsets.UTF_8));
                            combined.write(part);
                        }
                    }
                    collected = combined.toByteArray();
                    if (collected.length == 0) throw new java.io.IOException("logcat returned no client entries");
                } catch (Exception exception) {
                    collected = null;
                }
                byte[] result = collected;
                postIfActive(() -> {
                    inAppLogcat = result;
                    record(result == null ? "Client log failed: logcat could not be read" : "Client log collected");
                    if (!startShizukuClientLog(gamePackage)) {
                        collectingClientLog = false;
                        continueExport();
                    }
                });
            });
            return;
        }
        if (!startShizukuClientLog(gamePackage)) continueExport();
    }

    private boolean startShizukuClientLog(String gamePackage) {
        if (termuxStatusReady && !runtimeStatusInstalled) return false;
        if (!installed(TERMUX_PACKAGE) || !installed(gamePackage) || !installed(Dependencies.Kind.SHIZUKU.packageName)
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            record("Shizuku client log unavailable: check Termux, game, Shizuku and Termux permission");
            return false;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        String captureId = java.util.UUID.randomUUID().toString().replace("-", "");
        clientLogCaptureName = "client-" + captureId + ".log";
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", ModSelection.clientLogArguments(SETUP_PATH, gamePackage, captureId));
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop client log");
        Intent result = new Intent();
        result.setAction("jp.cradle.link.CLIENT_LOG_RESULT");
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
        try {
            if (startForegroundService(command) == null) {
                TermuxResultReceiver.clear(this, "jp.cradle.link.CLIENT_LOG_RESULT");
                record("Client log skipped: Termux service not found");
                return false;
            }
            collectingClientLog = true;
            ui.postDelayed(clientLogTimeout, CLIENT_LOG_TIMEOUT_MS);
            return true;
        } catch (SecurityException | IllegalStateException exception) {
            TermuxResultReceiver.clear(this, "jp.cradle.link.CLIENT_LOG_RESULT");
            record("Client log skipped: " + exception.getClass().getSimpleName());
            return false;
        }
    }

    private void finishClientLog(String event) {
        ui.removeCallbacks(clientLogTimeout);
        TermuxResultReceiver.clear(this, "jp.cradle.link.CLIENT_LOG_RESULT");
        collectingClientLog = false;
        record(event);
        continueExport();
    }

    private void continueExport() {
        logFolder = savedLogFolder();
        if (logFolder == null) {
            if (inAppLogcat != null && exportCaptureCache == null) {
                byte[] capture = inAppLogcat;
                executeIfActive(executor, () -> {
                    String cacheName = null;
                    try { cacheName = ExportCapture.save(getCacheDir(), capture); }
                    catch (IOException error) { record("Client log save failed: " + error.getClass().getSimpleName()); }
                    String saved = cacheName;
                    postIfActive(() -> {
                        exportCaptureCache = saved;
                        chooseLogFolder();
                    });
                });
            } else chooseLogFolder();
            return;
        }
        buildZip();
    }

    private void chooseLogFolder() {
        Toast.makeText(this, R.string.select_log_folder, Toast.LENGTH_LONG).show();
        Intent choose = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
        choose.putExtra(Intent.EXTRA_LOCAL_ONLY, true);
        choose.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
        startActivityForResult(choose, LOG_FOLDER_REQUEST);
    }

    private void buildZip() {
        exportPhase = 1;
        exportStep = 1;
        render();
        Uri folder = logFolder;
        byte[] client = inAppLogcat;
        boolean freshClient = freshClientLog;
        String captureName = clientLogCaptureName;
        String cacheName = exportCaptureCache;
        exportCaptureCache = null;
        String appText = diagnosticsText() + "\n" + recentLogSnapshot();
        executeIfActive(executor, () -> {
            ExportCapture.delete(getCacheDir(), cacheName);
            try {
                LogZip.Result saved = LogZip.save(getContentResolver(), folder, appText, client, freshClient, captureName, group -> postIfActive(() -> {
                    exportStep = group + 2;
                    render();
                }), new Date());
                postIfActive(() -> {
                    exportResult = saved;
                    exportPhase = 2;
                    record("Logs zip written: " + saved.name);
                    render();
                });
            } catch (Exception exception) {
                postIfActive(() -> {
                    exportPhase = 3;
                    record("Logs zip failed: " + exception.getClass().getSimpleName());
                    render();
                });
            }
        });
    }

    private void shareZip() {
        if (exportResult == null) return;
        Intent send = new Intent(Intent.ACTION_SEND);
        send.setType("application/zip");
        send.putExtra(Intent.EXTRA_STREAM, exportResult.uri);
        send.setClipData(ClipData.newRawUri(exportResult.name, exportResult.uri));
        send.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        startActivity(Intent.createChooser(send, null));
    }

    private void openFolder(String path) {
        Uri directory = DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:" + path);
        Intent view = new Intent(Intent.ACTION_VIEW);
        view.setDataAndType(directory, DocumentsContract.Document.MIME_TYPE_DIR);
        try {
            startActivity(view);
        } catch (ActivityNotFoundException exception) {
            try {
                startActivity(new Intent(DownloadManager.ACTION_VIEW_DOWNLOADS));
            } catch (ActivityNotFoundException ignored) {
                Toast.makeText(this, path, Toast.LENGTH_LONG).show();
            }
        }
    }

    private void stopRelayVpn() {
        GameProxyVpnService.disconnect();
        stopService(new Intent(this, GameProxyVpnService.class));
    }

    private void startRelayVpn() {
        try {
            Intent service = new Intent(this, GameProxyVpnService.class).putExtra("gamePackage", clientPackage(selectedRegion()));
            if (startForegroundService(service) == null) throw new IllegalStateException("VPN service unavailable");
            vpnStartDeadline = SystemClock.elapsedRealtime() + 30_000;
            record("Relay start requested");
        } catch (RuntimeException exception) {
            playStep = RuntimeState.playStepAfterVpnFailure(playStep);
            reportError("RELAY_DISPATCH", exception.getClass().getSimpleName());
            refreshWizard();
        }
    }

    @Override
    protected void onStart() {
        super.onStart();
        visible = true;
        foreground = true;
        TermuxResultReceiver.attach(this);
        if (modBusy && !getSharedPreferences("termux-operations", MODE_PRIVATE).contains("jp.cradle.link.MOD_RESULT")) {
            modBusy = false;
            modLabelRes = R.string.apply_mods;
        }
        restoreAccountCreation();
        checkTermuxStatus();
        InstallResultReceiver.resumePending(this);
        refreshVpnButton();
        refreshWizard();
        checkServices();
        checkAppUpdate();
        checkServerUpdate();
        if (shizukuRecheck || (screen == Screen.MOD && !Boolean.TRUE.equals(shizukuRunning))) {
            shizukuRecheck = false;
            if (screen == Screen.MOD) checkShizuku();
        }
    }

    @Override
    protected void onStop() {
        visible = false;
        lastServiceCheckAt = 0;
        foreground = false;
        TermuxResultReceiver.detach(this);
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        super.onStop();
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        outState.putInt("region", selectedRegionIndex);
        outState.putLong("startDeadline", startDeadline);
        outState.putBoolean("stopping", stopping);
        outState.putBoolean("stoppingRemote", stoppingRemote);
        outState.putBoolean("restartStackAfterStop", restartStackAfterStop);
        outState.putBoolean("maintenanceRequested", maintenanceRequested);
        outState.putString("maintenanceDelete", maintenanceDelete);
        outState.putLong("maintenanceDeadline", maintenanceDeadline);
        outState.putLong("runtimeProbeAt", runtimeProbeAt);
        outState.putInt("updatePhase", updatePhase.ordinal());
        if (selectedServerBuild != null) {
            outState.putString("selectedServerCommit", selectedServerBuild.commit);
            outState.putString("selectedServerHash", selectedServerBuild.sha256);
        }
        outState.putInt("screen", screen.ordinal());
        int[] stack = new int[backStack.size()];
        int position = 0;
        for (Screen item : backStack) stack[position++] = item.ordinal();
        outState.putIntArray("stack", stack);
        outState.putBoolean("noClientDismissed", noClientDismissed);
        outState.putBoolean("unModDone", unModDone);
        outState.putBoolean("unDataDone", unDataDone);
        outState.putBoolean("unFilesDone", unFilesDone);
        outState.putBoolean("freshClientLog", freshClientLog);
        outState.putString("clientLogCaptureName", clientLogCaptureName);
        outState.putString("exportCaptureCache", exportCaptureCache);
        outState.putInt("playStep", playStep);
        outState.putLong("vpnStartDeadline", vpnStartDeadline);
        outState.putBoolean("playSawStart", playSawStart);
        outState.putBoolean("modBusy", modBusy);
        outState.putBoolean("modRestoring", modRestoring);
        if (pendingModSelection != null) {
            outState.putBoolean("pendingMod", true);
            outState.putBoolean("pendingModGm", pendingModSelection.gm);
            outState.putBoolean("pendingModLua", pendingModSelection.lua);
            outState.putString("pendingModGateMode", pendingModSelection.gateMode);
            outState.putString("pendingModGateOrigin", pendingModSelection.gateOrigin);
        }
        super.onSaveInstanceState(outState);
    }

    private synchronized void executeIfActive(ExecutorService service, Runnable task) {
        if (!destroyed) service.execute(task);
    }

    private synchronized void postIfActive(Runnable task) {
        if (!destroyed) ui.post(() -> {
            if (!destroyed) task.run();
        });
    }

    @Override
    protected synchronized void onDestroy() {
        destroyed = true;
        ui.removeCallbacks(updateProgressPoll);
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        ui.removeCallbacks(clientLogTimeout);
        ui.removeCallbacksAndMessages(null);
        executor.shutdownNow();
        updateExecutor.shutdownNow();
        accountExecutor.shutdownNow();
        super.onDestroy();
    }
}
