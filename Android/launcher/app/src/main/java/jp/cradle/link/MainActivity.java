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
import android.content.pm.PackageInstaller;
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
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.FutureTask;

import jp.cradle.link.RuntimeUpdate.Phase;

public final class MainActivity extends Activity {
    private enum Screen { MAIN, SETTINGS, ACCOUNT, REGION, CLIENT_CDN, CLIENT_CHECK, DISPLAY, LANGUAGE, MOD, DIAG, EXPORT, UNINSTALL, UPDATES, ONLINE, DEVELOPER }

    private enum HomeSetting {
        FILES(Screen.CLIENT_CHECK, R.string.client_manage_title),
        MODS(Screen.MOD, R.string.set_mod),
        CONNECTION(Screen.REGION, R.string.settings_game_connection),
        ONLINE(Screen.ONLINE, R.string.set_online),
        DISPLAY(Screen.DISPLAY, R.string.set_display),
        UPDATES(Screen.UPDATES, R.string.set_update),
        DIAGNOSTICS(Screen.DIAG, R.string.diagnostics),
        DEVELOPER(Screen.DEVELOPER, R.string.dev_options_title);

        final Screen screen;
        final int title;

        HomeSetting(Screen screen, int title) {
            this.screen = screen;
            this.title = title;
        }
    }

    private static final int VPN_REQUEST = 10;
    private static final int TERMUX_PERMISSION_REQUEST = 11;
    private static final int TERMUX_STOP_PERMISSION_REQUEST = 12;
    private static final int LOG_FOLDER_REQUEST = 13;
    private static final int TERMUX_MOD_PERMISSION_REQUEST = 15;
    private static final int TERMUX_UPDATE_PERMISSION_REQUEST = 16;
    private static final int WIZARD_PERMISSION_REQUEST = 17;
    private static final int CLIENT_CDN_PERMISSION_REQUEST = 18;
    private static final int OFFICIAL_APK_REQUEST = 19;
    private static final int OFFICIAL_UNINSTALL_REQUEST = 20;
    private static final int NOTIFICATION_PERMISSION_REQUEST = 21;
    /** The VPN consent asked at the PLAY tap (see {@link #askPlayQuestions}); {@link #VPN_REQUEST} is the later fallback. */
    private static final int PLAY_VPN_REQUEST = 22;
    private static final int DB_TOOL_REQUEST = 23;
    private static final int TERMUX_BATTERY_SETUP_REQUEST = 24;
    private static final int LAUNCHER_BATTERY_SETUP_REQUEST = 25;
    private static final int DEV_INSPECT_APK_REQUEST = 26;
    private static final String CLIENT_CDN_PROGRESS_RESULT = "jp.cradle.link.CLIENT_CDN_PROGRESS_RESULT";
    private static final String CLIENT_CDN_APPLY_RESULT = "jp.cradle.link.CLIENT_CDN_APPLY_RESULT";
    private static final String PRELOAD_COMPAT_RESULT = "jp.cradle.link.PRELOAD_COMPAT_RESULT";
    private static final String TERMUX_PACKAGE = TermuxCommands.PACKAGE;
    private static final String TERMUX_RUN_PERMISSION = TermuxCommands.PERMISSION;
    private static final String SETUP_PATH = "/data/data/com.termux/files/home/.local/share/infinite-loop/setup.sh";
    private static final String UNINSTALL_ACTION = "jp.cradle.link.UNINSTALL_RESULT";
    private static final String MOD_RESULT_ACTION = "jp.cradle.link.MOD_RESULT";
    /** The answer to `setup.sh mod-alive`, asked while a MOD command's own answer is awaited; see {@link ModLiveness}. */
    private static final String MOD_ALIVE_ACTION = "jp.cradle.link.MOD_ALIVE";
    /** The answer of {@code setup.sh mod-list}: the MODs the MOD screen offers one by one. */
    private static final String MOD_LIST_ACTION = "jp.cradle.link.MOD_LIST_RESULT";
    private static final long MOD_LIST_TIMEOUT_MS = 30_000;
    /** Deadlines (elapsedRealtime) of the Termux commands that hold a button busy; see {@link BusyDeadline}. */
    private static final String BUSY_DEADLINES = "busy-deadlines";
    private static final String BUSY_MOD = "mod";
    private static final String BUSY_CLIENT_FILES = "clientFiles";
    private static final String BUSY_UNINSTALL = "uninstall";
    /** Suffix of the key that keeps a busy command's {@link ModLiveness} state beside its deadline. */
    private static final String BUSY_LIVENESS = ".liveness";
    private static final String SHIZUKU_ACTION = "jp.cradle.link.SHIZUKU_RESULT";
    private static final String RUNTIME_STATE_ACTION = "jp.cradle.link.RUNTIME_STATE";
    private static final String STACK_START_ACTION = "jp.cradle.link.STACK_START_RESULT";
    private static final String ACCOUNT_CREATE_ACTION = "jp.cradle.link.ACCOUNT_CREATE";
    private static final String UPDATE_STATUS_ACTION = "jp.cradle.link.UPDATE_STATUS";
    private static final String UPDATE_ACTION = "jp.cradle.link.UPDATE_RESULT";
    private static final String STATUS_ACTION = "jp.cradle.link.TERMUX_STATUS";
    private static final long SHIZUKU_CHECK_TIMEOUT_MS = ShizukuState.CHECK_TIMEOUT_MS;
    /** How old a "Shizuku is running" answer may be when the MOD screen shows again before it is asked again. */
    private static final long SHIZUKU_RECHECK_MS = 30_000;
    // The guest gives each service up to three minutes while its process lives and reports a failure at once; this window is
    // the backstop for a start that stops making progress, and every service that comes online renews it.
    private static final long START_TIMEOUT_MS = 200_000;
    /** How long "I pasted it" waits for Termux to answer before saying the command has not run. */
    private static final long BOOTSTRAP_CHECK_MS = 10_000;
    private static final long PROBE_INTERVAL_MS = 2_000;
    /** Local port checks are cheap, so a start or stop in progress is noticed within half a second. */
    private static final long ACTIVE_PROBE_INTERVAL_MS = 500;
    private static final long IDLE_PROBE_INTERVAL_MS = 15_000;
    private static final long UPDATE_CHECK_INTERVAL_MS = 15 * 60_000;
    private static final long CLIENT_LOG_TIMEOUT_MS = 60_000;
    private static final long ACCOUNT_CREATE_TIMEOUT_MS = 60_000;
    private static final ExecutorService ACCOUNT_EXECUTOR = Executors.newSingleThreadExecutor();
    // These jobs outlive an Activity and are single-flight across rotation and repeated polls.
    private static final InstallSessionWork INSTALL_SWEEP_WORK = new InstallSessionWork(InstallSessionWork.THREAD);
    private static final InstallSessionWork INSTALL_STATUS_WORK = new InstallSessionWork(InstallSessionWork.THREAD);
    private static final InstallSessionWork GAME_INSTALL_WORK = new InstallSessionWork(InstallSessionWork.THREAD);
    private static final int[] SERVICE_PORTS = {27017, 8080, 2335, 18084};
    private static final String[] LANGUAGE_TAGS = {"", "ja", "en", "ko", "zh-CN", "zh-TW"};
    private static final String[] LANGUAGE_NAMES = {null, "日本語", "English", "한국어", "简体中文", "繁體中文"};
    private static final RegionProfile[] REGIONS = {
        new RegionProfile("EN", "com.kurogame.punishing.grayraven.en"),
        new RegionProfile("JP", "com.herogame.gplay.punishing.grayraven.jp"),
        new RegionProfile("TW", "com.kurogame.punishing.grayraven.tw"),
        new RegionProfile("KR", "com.kurogame.punishing.grayraven.kr")
        // CN は未対応。
        // new RegionProfile("CN", "com.kurogame.haru.hero")
    };

    static volatile boolean foreground;

    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final ExecutorService updateExecutor = Executors.newSingleThreadExecutor();
    private boolean officialApkWorking;
    private boolean localApkWorking;
    private final Runnable apkInstallPoll = new Runnable() {
        @Override public void run() {
            if (destroyed || !visible) return;
            resumePendingGameInstall();
            if (officialApkState().getInt("session", -1) >= 0) ui.postDelayed(this, 1500);
        }
    };
    private int officialPreparedSession = -1;
    private final List<java.lang.ref.WeakReference<Dialog>> shownDialogs = new ArrayList<>();
    private volatile boolean uninstallPromptActive;
    private volatile boolean windowFocused;
    private final ExecutorService accountExecutor = Executors.newSingleThreadExecutor();
    /** Asks the online program; adding a friend takes a thread for up to a minute, the screen's questions the other. */
    private final ExecutorService onlineExecutor = Executors.newFixedThreadPool(2);
    private final Runnable onlinePoll = this::pollOnline;
    private OnlinePlay.Snapshot onlineSnapshot;
    /** The program was asked at least once since this screen opened. */
    private boolean onlineAsked;
    private boolean onlineAdding;
    private long onlineEndSentAt;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private boolean destroyed;
    private final Runnable probe = this::checkServices;
    private final Runnable updateVpnButton = this::refreshVpnButton;
    private final ArrayDeque<Screen> backStack = new ArrayDeque<>();
    private final List<String> playerNames = new ArrayList<>();
    private final List<String> playerLabels = new ArrayList<>();
    private final List<Long> playerUids = new ArrayList<>();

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
    /** The Updates screen's server update text, percent and bar while an update runs (see updateRuntimeProgress). */
    private TextView updatesDetail;
    private TextView updatesPercent;
    private UiKit.Progress updatesProgress;
    private Screen screen = Screen.MAIN;
    private Screen renderedScreen;
    /** The back stack depth of the rendered screen, to tell a forward move from a back move. */
    private int renderedDepth;
    /** What the last full render showed (see renderSignature) and when it ran, for ScreenRefresh.skip. */
    private String renderedSignature;
    private long renderedAt;
    /** True only while a service probe refreshes the screen: the one refresh that may keep an unchanged screen. */
    private boolean periodicRefresh;
    private boolean refreshSkipLogged;
    /** The home status the last render showed, to speak a change once; 0 while another screen shows. */
    private int shownHeadlineRes;
    /** TalkBack's reading position to put back after the next rebuild: one key per view and the focused index. */
    private List<String> focusKeys;
    private int focusIndex = -1;
    /** After a move to another screen, TalkBack starts at that screen's first heading (its title). */
    private boolean focusHeading;
    /** A status change to speak once the rebuilt screen is laid out, and the headline that shows it. */
    private String pendingAnnouncement;
    private View pendingAnnouncementView;
    private int renderGeneration;

    private boolean updateChecking;
    private long lastUpdateCheckAt;
    /** When the published server build last answered in this screen (elapsedRealtime, 0: not yet; see PollPlan). */
    private long lastServerCheckAt;
    /** The installed games while the package watch runs (see installedClients); null: look them up again. */
    private List<String> installedClientsCache;
    private android.content.BroadcastReceiver clientWatch;
    /**
     * Watches the recorded install session while the launcher is in front: shows its confirmation again, or abandons a
     * session nobody will finish so the install and update buttons never stay disabled.
     */
    private final Runnable installSessionCheck = this::checkInstallSession;
    private final SharedPreferences.OnSharedPreferenceChangeListener installStateChanged = (state, key) -> {
        if (InstallResultReceiver.FAILURE_KEY.equals(key)) {
            if (MainActivity.this.visible) showInstallFailure();
            return;
        }
        if (!MainActivity.this.visible) return;
        if (key == null || "id".equals(key)) {
            // A new session to watch, or one that ended: look again soon (see InstallSessionCheck).
            scheduleInstallSessionCheck(InstallSessionCheck.POLL_MS);
        }
        if ((key == null || "id".equals(key) || "session".equals(key)) &&
                (screen == Screen.MAIN || screen == Screen.SETTINGS || screen == Screen.UPDATES || screen == Screen.CLIENT_CHECK || screen == Screen.MOD)) render();
    };

    private void scheduleInstallSessionCheck(long delay) {
        ui.removeCallbacks(installSessionCheck);
        if (visible && InstallResultReceiver.pending(this)) ui.postDelayed(installSessionCheck, delay);
    }

    private void checkInstallSession() {
        if (destroyed || !visible) return;
        int id = InstallResultReceiver.recordedId(this);
        if (id < 0) return;
        Context app = getApplicationContext();
        boolean focused = hasWindowFocus();
        if (!INSTALL_STATUS_WORK.start(() -> {
            PackageInstaller.SessionInfo session;
            try {
                session = app.getPackageManager().getPackageInstaller().getSessionInfo(id);
            } catch (RuntimeException error) {
                LogDetail.event("install", "install session " + id + " check failed: " + LogDetail.brief(error));
                postIfActive(() -> scheduleInstallSessionCheck(InstallSessionCheck.POLL_MS));
                return;
            }
            postIfActive(() -> {
                if (!visible) return;
                long next = InstallResultReceiver.resumePending(this, id, session, focused && hasWindowFocus());
                if (next >= 0) scheduleInstallSessionCheck(next);
            });
        })) scheduleInstallSessionCheck(InstallSessionCheck.POLL_MS);
    }
    private boolean appCheckFailed;
    private boolean updateCheckFailed;
    private boolean updateChecked;
    /** The app update or dependency download runs as a {@link BackgroundJobs} job; these mirror it (see readJobs). */
    private boolean appUpdating;
    private String availableTag;
    private boolean dependencyBusy;
    private static final String APP_UPDATE_JOB = "app-update";
    private static final String DEPENDENCY_JOB = "dependency";
    private final Runnable jobWatcher = () -> postIfActive(this::syncJobs);
    private boolean termuxStatusReady;
    private boolean runtimeStatusInstalled;
    /** termuxStatusReady came from the last answer, kept in the setup prefs, and this Activity has not heard Termux yet. */
    private boolean termuxStatusAssumed;
    /** When Termux last answered the status check in this screen (elapsedRealtime, 0: not yet; see PollPlan). */
    private long termuxStatusAt;
    private String dependencyStatus = "";
    private SetupFlow.Step wizardStep = SetupFlow.Step.BUSY;
    private SetupFlow.Step wizardBase = SetupFlow.Step.BUSY;
    private boolean fullScreenWizard;
    private boolean setupFailed;
    private boolean setupFinished;
    private boolean noClientDismissed;
    /** The selected region's game was installed at the last wizard refresh; true until the first one has looked. */
    private boolean clientInstalled = true;
    /** "I pasted it" was tapped: install once Termux answers the status check, or say the command did not run. */
    private boolean installAfterStatus;
    /**
     * Back from Termux with the command copied and Termux not yet ready: a status answer then starts the install. The
     * wizard shows "Checking…" meanwhile instead of asking "Did you paste it?"; with no answer the question comes back.
     */
    private boolean installWhenTermuxAnswers;
    /** The first install waits until the battery questions have been answered or skipped. */
    private boolean batteryInstallPending;
    private int batteryQuestion;
    private final Runnable pasteReturnTimeout = () -> {
        LauncherLog.event("timer", "Return check fired after " + timerAge("pasteReturn")
            + (installWhenTermuxAnswers ? ": Termux has not answered; the I pasted it button is back" : ": Termux already answered"));
        if (!installWhenTermuxAnswers) return;
        installWhenTermuxAnswers = false;
        refreshWizard();
    };
    private final Runnable bootstrapCheckTimeout = () -> {
        LauncherLog.event("timer", "Bootstrap check fired after " + timerAge("bootstrap")
            + (installAfterStatus ? ": Termux has not answered the status check" : ": Termux already answered"));
        if (!installAfterStatus) return;
        installAfterStatus = false;
        errorText = getString(R.string.err_bootstrap_not_run);
        refreshWizard();
    };
    private int playStep;
    /**
     * {@link LogFlow} ids of the user actions under way, so that every line of one action can be found together. Static: a
     * screen recreated in the same process carries on the same flow.
     */
    private static volatile String playFlow;
    private static volatile String serverFlow;
    private static volatile String runtimeFlow;
    private static volatile String apkFlow;
    private static volatile String appUpdateFlow;
    private static volatile String dependencyFlow;
    private static volatile String accountFlow;
    private static volatile String maintenanceFlow;
    private static volatile String exportFlow;
    /** Whether {@link #playFlow} got past {@link #beginPlay}: only then does play step 0 mean that it ended. */
    private static volatile boolean playBegun;
    private String lastErrorCode;
    /** The detail reported with {@link #lastErrorCode}; a fix that depends on it (which app to install again) reads it. */
    private String lastErrorDetail;
    private record PreloadCompatibility(String region, String version, String build, String matrixHash) { }
    private PreloadCompatibility preloadCompatibility;
    private String preloadPlayRegion;
    private boolean preloadWaitingForProbe;
    /** Play was tapped while the service state was stale: the probe it started carries the tap through when it ends. */
    private boolean playWaitingForProbe;
    private long vpnStartDeadline;
    /** The relay already got its one automatic retry since it last connected. */
    private boolean relayRetried;
    /** Android refused the relay start because the launcher was in the background: tried once more on return. */
    private boolean relayStartPending;
    private boolean playSawStart;
    private RuntimeUpdate runtimeUpdate;
    private boolean runtimeMetadataChecking;
    private UpdateChecker.ServerBuild selectedServerBuild;
    private Phase updatePhase = Phase.IDLE;
    private String updateDetail = "";
    private int installPhase = -1;
    private float updateFraction = -1f;
    private int updateStage = -1;
    private float updateInStage = -1f;
    private float appFraction = -1f;
    private float dependencyFraction = -1f;
    private long updateStartedAt;
    private long updateStatusProbeAt;
    /**
     * A failure the status probe read from the update's journal while Termux's own result (with the whole output) was
     * still on its way, and when (elapsedRealtime). Used only if that result does not come within RESULT_GRACE_MS.
     */
    private String updateExitDetail;
    private long updateExitSeenAt;
    /** Status answers in a row that found neither the update's journal nor its process (UpdateStatus.neverStarted). */
    private int updateMissingAnswers;
    /** When the update's progress was last read from the log folder (elapsedRealtime); the poll itself ticks every second. */
    private long updateFolderReadAt;
    /** A read of the update's progress from the log folder is running on the executor (set on the UI thread). */
    private final java.util.concurrent.atomic.AtomicBoolean updateFolderReading = new java.util.concurrent.atomic.AtomicBoolean();
    /** The update's current step in the user's language, once known: the shown elapsed time is rebuilt from it every second. */
    private String updateStepLabel;
    /** When PLAY asked for a server update first (elapsedRealtime, 0 for none): it opens the game once that update is done. */
    private long playUpdateAskedAt;
    /** The launcher version PLAY already started a server update for in this run (see ServerUpdateFlow.updateBeforePlay). */
    private String playUpdateTriedFor;
    private int selectedRegionIndex = 1;
    private String playerCurrent = "";
    private boolean playerSynced;
    private boolean playerSyncing;
    private boolean accountChanging;
    private boolean accountDeleting;
    private boolean maintenanceRequested;
    private String maintenanceDelete;
    /** The maintenance that runs now deletes an account (not only lists them): the account screen says which. */
    private boolean maintenanceDeleting;
    private long maintenanceDeadline;
    private boolean restartStackAfterStop;
    /** A restart from the relay error's fix: once the server is up again, PLAY continues without another tap. */
    private boolean playAfterRestart;
    /** When the restart that should end in PLAY was asked for (elapsedRealtime); a much later finish opens nothing. */
    private long playAfterRestartAt;
    private RuntimeState runtimeState = RuntimeState.read("");
    private long runtimeProbeAt = -1;
    /** When the port check last saw another answer (elapsedRealtime; 0: not since the screen showed), for stateInterval. */
    private long portsChangedAt;
    private boolean stateSteady;
    private volatile boolean visible;
    private boolean probing;
    private long lastServiceCheckAt;
    private long startDeadline;
    private int startProgress;
    private boolean stopping;
    private boolean stoppingRemote;
    private boolean lastTimedOut;
    private int onlineServices = -1;
    private final boolean[] serviceUp = new boolean[SERVICE_PORTS.length];
    private long runningSince;
    private boolean vpnConnected;
    /** Asks before an action would close the running game (see {@link #askBeforeClosingGame}). */
    private final GameGuard gameGuard = new GameGuard();
    private Dialog gameGuardDialog;
    /** Asks before a large download on mobile data (see {@link #askBeforeMeteredDownload}). */
    private final MeteredDownload meteredDownload = new MeteredDownload();
    private Dialog meteredDialog;
    /** The system question PLAY is waiting for (a request code), or 0; its answer carries the PLAY on. */
    private int playQuestion;
    /** One-shot: the VPN consent was just given at the PLAY tap, so the PLAY it carries on does not ask for it again. */
    private boolean playVpnAnswered;
    private String errorText;
    /** The uninstall screen's "Restore MODs" state as last drawn (state tracking reads this instead of the package manager). */
    private UninstallState.Restore shownRestore;
    /** Downloads of Termux or Shizuku that failed in a row; from the second one a direct APK link is offered too. */
    private int dependencyFailures;
    /** After a repeated dependency download failure: the direct APK link offered under the error, and whose APK it is. */
    private String dependencyManualUrl;
    private String dependencyManualTitle;
    /** The errorText that {@link #errorFix} belongs to; any other errorText (or none) shows no fix button. */
    private String errorFixText;
    private ErrorHints.Fix errorFix = ErrorHints.Fix.NONE;
    /** What a long press on {@link #errorFixText} copies for a support message. */
    private String errorReport;
    /** The errorText whose entrance animation already played, so a re-render does not replay it. */
    private String errorAnimated;
    /** The custom-server address as typed on the region screen; saved only once usable (see {@link #commitAddress}). */
    private String addressDraft;
    private EditText addressField;
    /** The user tried to turn the custom server on without a usable address: the hint shows even for an empty field. */
    private boolean addressInsist;
    private String notice;
    /** A home-screen shortcut still to run ({@link LauncherShortcuts}), and how often it has waited for the server. */
    private String shortcut;
    private int shortcutTries;
    private final Runnable shortcutRun = this::runShortcut;
    private ModSelection pendingModSelection;
    /** The MOD list the runtime printed last (kept in "client-mods" across runs), or null while none was read. */
    private ModCatalog modCatalog;
    private boolean modCatalogCacheRead;
    /** IDLE: the list should be read (again) when the MOD screen shows; READING: asked; READ; FAILED: asked, no list. */
    private enum ModListState { IDLE, READING, READ, FAILED }
    private ModListState modListState = ModListState.IDLE;
    private long modListOperation;
    private long modListAskedAt;
    private boolean modBusy;
    /** The running MOD command is the MOD update the launcher started by itself after a server update (ModRefresh). */
    private boolean modAuto;
    /** A PLAY that ended in a server update waits for the MOD update before the game opens (ModRefresh.playAfter). */
    private boolean playAfterMods;
    private long playAfterModsAt;
    /** Shizuku was asked about for the MOD update a server update left due (ModRefresh.State.shizukuAsked). */
    private boolean modRefreshShizukuAsked;
    /** Whether Shizuku's service answers rish: null until checked. */
    private Boolean shizukuRunning;
    private boolean shizukuUnauthorized;
    private boolean shizukuChecking;
    private long shizukuCheckedAt;
    private long shizukuOperationId;
    /** Shizuku checks in a row that got no usable answer: two mean Termux did not run them (ShizukuState.next). */
    private int shizukuNoAnswers;
    /** FLAG_KEEP_SCREEN_ON is set while a MOD command runs. */
    private boolean keepingScreenOn;
    private boolean shizukuPrompt;
    private boolean shizukuRecheck;
    private boolean modRestoring;
    private int modLabelRes = R.string.apply_mods;
    private int modProgressPhase;
    private boolean collectingClientLog;
    private byte[] inAppLogcat;
    private boolean freshClientLog;
    private String clientLogCaptureName;
    private String exportCaptureCache;
    private boolean restoringExportCapture;
    private boolean exportAfterRestore;
    private Uri logFolder;
    /** A wrong folder was picked once in this export: a second one exports without the server logs instead of asking again. */
    private boolean logFolderAskedAgain;
    /** Whether the last read of the update progress from the log folder worked; written off the UI thread. */
    private volatile boolean logFolderReadable;
    private int exportPhase;
    private int exportStep;
    private LogZip.Result exportResult;
    private long[] exportSizes;
    /** The log folder picker is open for an export; its answer reaches a recreated screen too. */
    private boolean exportPickerOpen;
    /** Only the shared files step is remembered per screen: Download/InfiniteLoop fills again as the launcher runs. */
    private boolean unFilesDone;
    /** The uninstall screen asked Termux about Shizuku once on its own (see restoreModsRow). */
    private boolean uninstallShizukuAsked;
    private int unBusy;
    /** Client files went quiet past their deadline: one more progress check was asked before the button is freed. */
    private boolean clientFilesLastCheck;
    private final Runnable busyDeadlineCheck = this::checkBusyDeadlines;
    private final Runnable modLivenessCheck = this::checkModLiveness;

    private final Runnable updateProgressPoll = new Runnable() {
        @Override
        public void run() {
            if (destroyed || updatePhase != Phase.INSTALLING) return;
            // In the background nothing here can be shown and Termux's answers wait for the screen anyway: onStart starts
            // this again, and its first run checks the deadline and asks for the status at once.
            if (!visible) return;
            // On the monotonic clock: a time correction on the phone must not end (or stretch) the wait.
            if (ServerUpdateFlow.updateTimedOut(runtimeUpdate.deadline(), SystemClock.elapsedRealtime(), runtimeUpdate.expires(),
                    System.currentTimeMillis(), RuntimeUpdate.TIMEOUT_MS)) {
                LauncherLog.event("timer", "Runtime update deadline passed after "
                    + seconds(SystemClock.elapsedRealtime() - updateStartedAt) + " (step: " + clip(updateDetail, 120)
                    + ", install phase " + installPhase + ")");
                finishRuntimeUpdate(false, "Runtime update timed out");
                return;
            }
            long now = SystemClock.elapsedRealtime();
            if (updateExitDetail != null && now - updateExitSeenAt >= UpdateStatus.RESULT_GRACE_MS) {
                LauncherLog.event("update", "Termux's result did not come " + seconds(now - updateExitSeenAt)
                    + " after the journal said the update failed: using the journal's reason");
                finishRuntimeUpdate(false, updateExitDetail);
                return;
            }
            if (updateExitDetail == null && (updateStatusProbeAt == 0 || now - updateStatusProbeAt >= 5_000)) {
                updateStatusProbeAt = now;
                queryUpdateStatus();
            }
            // The elapsed time on screen moves every second, between the progress reads below.
            tickUpdateElapsed();
            // With a granted folder the progress is read from it every two seconds; without one, or while it has nothing to
            // read, Termux's status answer (every five seconds above) carries it, so the update never has to ask for a folder.
            Uri folder = savedLogFolder();
            // One read at a time: a slow storage provider must not pile reads up in front of the service probes.
            boolean readFolder = folder != null
                && PollPlan.readMayStart(updateFolderReading.get(), now, updateFolderReadAt, 2_000);
            if (readFolder) {
                updateFolderReadAt = now;
                updateFolderReading.set(true);
            }
            if (readFolder) executeIfActive(executor, () -> {
                try {
                    String step = LogExport.lastLine(getContentResolver(), folder, "update-progress.txt", "");
                    boolean readable = step != null;
                    if (readable != logFolderReadable) LauncherLog.event("update", "Update progress now comes from "
                        + (readable ? "the log folder" : "Termux's status answer: the log folder has no progress to read"));
                    logFolderReadable = readable;
                    if (!readable) return;
                    // apt and pip print far more than 16 KB between two phases, so look further back for the last one.
                    List<String> phases = "Installing".equals(step)
                        ? LogExport.lines(getContentResolver(), folder, "install.log.tmp", "phase=", 262144) : new ArrayList<>();
                    showUpdateProgress(step, phases);
                } finally {
                    updateFolderReading.set(false);
                }
            });
            ui.postDelayed(this, 1000);
        }
    };

    /** Rebuilds the update's step line with the elapsed time now; only the text views change, not the bars. */
    private void tickUpdateElapsed() {
        if (updateStepLabel == null) return;
        updateDetail = getString(R.string.updating_server_step, updateStepLabel,
            ServerUpdateFlow.elapsed(SystemClock.elapsedRealtime() - updateStartedAt));
        if (runtimeDetail != null) runtimeDetail.setText(updateDetail);
        if (updatesDetail != null) updatesDetail.setText(updateDetail);
    }

    /** Shows the update's step and install phases; may be called from any thread. */
    private void showUpdateProgress(String step, List<String> phases) {
        String elapsed = ServerUpdateFlow.elapsed(SystemClock.elapsedRealtime() - updateStartedAt);
        String label;
        int index = -1;
        if ("Installing".equals(step)) {
            label = getString(R.string.progress_install);
            if (!phases.isEmpty()) {
                label += " · " + localizedStep(ProgressSteps.phaseName(phases.get(phases.size() - 1)));
                index = ProgressSteps.furthestInstallPhase(phases);
            }
        } else {
            label = localizedStep(step);
        }
        String text = getString(R.string.updating_server_step, label, elapsed);
        String stepLabel = label;
        int phaseIndex = index;
        postIfActive(() -> {
            if (updatePhase != Phase.INSTALLING) return;
            updateStepLabel = stepLabel;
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
    }

    private final Runnable accountCreateTimeout = () -> {
        LauncherLog.event("timer", "Account creation got no answer after " + timerAge("accountCreate"));
        accountFlow = LogFlow.end(accountFlow, "no answer from Termux in time");
        finishAccountCreate();
        playerSynced = false;
        reportError("ACCOUNT_ADD", "Account creation result timed out");
        if (runtimeState.mode == RuntimeState.Mode.LOCAL) syncPlayers();
    };

    private final Runnable clientLogTimeout = () -> {
        LauncherLog.event("timer", "Client log command got no answer after " + timerAge("clientLog"));
        finishClientLog("Client log timed out");
    };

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
        LauncherLog.init(this);
        runtimeUpdate = new RuntimeUpdate(this);
        Context app = getApplicationContext();
        INSTALL_SWEEP_WORK.start(() -> AppUpdater.sweepOrphanSessions(app));
        pal = Palette.of(this);
        w = new Widgets(this, pal);
        if (savedInstanceState != null) {
            int restoredRegion = savedInstanceState.getInt("region", -1);
            selectedRegionIndex = restoredRegion >= 0 && restoredRegion < REGIONS.length ? restoredRegion : startupRegion(-1);
            batteryInstallPending = savedInstanceState.getBoolean("batteryInstallPending");
            batteryQuestion = savedInstanceState.getInt("batteryQuestion");
            pendingCdnApply = savedInstanceState.getString("pendingCdnApply");
            clientCdnApplying = savedInstanceState.getString("clientCdnApplying");
            clientCdnJob = savedInstanceState.getString("clientCdnJob");
            clientCdnFreshRegion = savedInstanceState.getString("clientCdnFreshRegion");
            pendingCdnOperation = savedInstanceState.getString("pendingCdnOperation");
            clientCdnOperation = savedInstanceState.getString("clientCdnOperation");
            clientAuditRegion = savedInstanceState.getString("clientAuditRegion");
            clientAuditPlan = savedInstanceState.getString("clientAuditPlan");
            clientAuditBytes = savedInstanceState.getLong("clientAuditBytes");
            clientAuditMissing = savedInstanceState.getInt("clientAuditMissing");
            startDeadline = savedInstanceState.getLong("startDeadline");
            startProgress = savedInstanceState.getInt("startProgress");
            stopping = savedInstanceState.getBoolean("stopping");
            stoppingRemote = savedInstanceState.getBoolean("stoppingRemote");
            restartStackAfterStop = savedInstanceState.getBoolean("restartStackAfterStop");
            playAfterRestart = savedInstanceState.getBoolean("playAfterRestart");
            playAfterRestartAt = savedInstanceState.getLong("playAfterRestartAt");
            playUpdateAskedAt = savedInstanceState.getLong("playUpdateAskedAt");
            playUpdateTriedFor = savedInstanceState.getString("playUpdateTriedFor");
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
            unFilesDone = savedInstanceState.getBoolean("unFilesDone");
            freshClientLog = savedInstanceState.getBoolean("freshClientLog");
            clientLogCaptureName = savedInstanceState.getString("clientLogCaptureName");
            exportCaptureCache = savedInstanceState.getString("exportCaptureCache");
            restoreExportState(savedInstanceState);
            if (exportCaptureCache != null) {
                restoringExportCapture = true;
                String cacheName = exportCaptureCache;
                executeIfActive(executor, () -> {
                    byte[] restored = null;
                    try { restored = ExportCapture.load(getCacheDir(), cacheName); }
                    catch (IOException error) {
                        record("Client log restore failed: " + error.getClass().getSimpleName());
                        logThrowable("export", "Kept client log could not be restored", error);
                    }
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
            // A relay start Android refused in the background runs when the launcher is in front again (onResume).
            relayStartPending = savedInstanceState.getBoolean("relayStartPending");
            playSawStart = savedInstanceState.getBoolean("playSawStart");
            modBusy = savedInstanceState.getBoolean("modBusy");
            modRestoring = savedInstanceState.getBoolean("modRestoring");
            modAuto = modBusy && savedInstanceState.getBoolean("modAuto");
            if (modBusy) modLabelRes = modRestoring ? R.string.restoring : modAuto ? R.string.mods_updating : R.string.building;
            playAfterMods = savedInstanceState.getBoolean("playAfterMods");
            playAfterModsAt = savedInstanceState.getLong("playAfterModsAt");
            if (savedInstanceState.getBoolean("pendingMod")) {
                ArrayList<String> pendingIds = savedInstanceState.getStringArrayList("pendingModIds");
                if (pendingIds != null) pendingModSelection = new ModSelection(pendingIds);
            }
        } else {
            String savedPackage = getPreferences(MODE_PRIVATE).getString("regionPackage", "");
            int saved = -1;
            for (int index = 0; index < REGIONS.length; index++) {
                if (REGIONS[index].packageName.equals(savedPackage)) saved = index;
            }
            int region = startupRegion(saved);
            if (region >= 0) selectedRegionIndex = region;
        }
        readJobs();
        long expires = runtimeUpdate.expires();
        if (expires > 0) {
            updatePhase = Phase.INSTALLING;
            if (runtimeFlow == null) runtimeFlow = LogFlow.start("runtime-update", "resumed: an update was already running when this screen started");
            updateStartedAt = ServerUpdateFlow.updateStartedAt(runtimeUpdate.deadline(), SystemClock.elapsedRealtime(), expires,
                System.currentTimeMillis(), RuntimeUpdate.TIMEOUT_MS);
            updateDetail = getString(R.string.updating_runtime_to);
            updateStepLabel = null;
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
        getSharedPreferences("apk-resource-swap", MODE_PRIVATE).edit().clear().apply();
        TermuxResultReceiver.clear(this, "jp.cradle.link.APK_RESOURCE_RESULT");
        LauncherLog.event("life", "onCreate " + (savedInstanceState == null ? "fresh" : "restored") + " "
            + describeIntent(getIntent()) + " screen=" + screen + " stack=" + backStack + " region=" + selectedRegion().name
            + " theme=" + Palette.theme(this) + " lang=" + Palette.prefs(this).getString("lang", "") + " runtimeUpdateExpires="
            + (expires > 0 ? seconds(expires - System.currentTimeMillis()) : "none") + " taskRoot=" + isTaskRoot() + heapNow());
        // A restored activity gets its original launch intent back: the alert was already handled the first time.
        if (savedInstanceState == null) openMainIfFromAlert(getIntent(), "onCreate");
        if (savedInstanceState == null) shortcut = LauncherShortcuts.take(getIntent());
        if (savedInstanceState == null) handleDebugIntent(getIntent());
        // The state only: onStart, which always comes next, builds the screen, so it is not built twice before it shows.
        readAvailableUpdate();
        updateWizardState();
    }

    private void go(Screen target) {
        backStack.addLast(screen);
        screen = target;
        if (target == Screen.EXPORT) openExport();
        if (target == Screen.MOD) {
            checkShizuku();
            // MODs may have been added or removed in Termux's Mods folder since the list was read.
            wantModList();
        }
        if (target == Screen.UNINSTALL) uninstallShizukuAsked = false;
        if (target == Screen.ACCOUNT && !playerSynced && !accountChanging && !playerSyncing) {
            if (runtimeState.mode == RuntimeState.Mode.LOCAL) syncPlayers();
            else if (onlineServices == 0) requestMaintenance(null);
        }
        render();
        scroll.scrollTo(0, 0);
    }

    private void goBack() {
        if (backStack.isEmpty()) {
            LauncherLog.event("nav", "back ignored on " + screen + ": nothing to go back to");
            return;
        }
        screen = backStack.removeLast();
        render();
        scroll.scrollTo(0, 0);
    }

    @Override
    public void onBackPressed() {
        LauncherLog.event("nav", "system back on " + screen + " depth=" + backStack.size()
            + (backStack.isEmpty() ? ": leaves the launcher" : "") + busyFlags());
        if (!backStack.isEmpty()) goBack();
        else super.onBackPressed();
    }

    private void render() {
        if (content == null) return;
        String signature = renderSignature();
        long renderNow = SystemClock.elapsedRealtime();
        if (ScreenRefresh.skip(periodicRefresh, renderedScreen == screen, renderedSignature, signature, renderedAt, renderNow)) {
            if (!refreshSkipLogged) {
                refreshSkipLogged = true;
                LauncherLog.event("a11y", "Periodic refresh on " + screen + ": nothing shown changed, the screen is kept"
                    + " (rebuilt again on a change or after " + seconds(ScreenRefresh.MAX_UNCHANGED_MS) + ")");
            }
            trackState();
            return;
        }
        if (ScreenRefresh.shownChanged(renderedScreen == screen, renderedSignature, signature)) refreshSkipLogged = false;
        keepScreenOnWhileModRuns();
        renderedSignature = signature;
        renderedAt = renderNow;
        boolean exploring = touchExploring();
        if (exploring) rememberReadingPosition();
        if (screen != Screen.MAIN || fullScreenWizard) shownHeadlineRes = 0;
        if (renderedScreen != screen) {
            LauncherLog.event("nav", (renderedScreen == null ? "first screen " : renderedScreen + " -> ") + screen
                + " depth " + renderedDepth + " -> " + backStack.size()
                + (screen == Screen.MAIN ? (fullScreenWizard ? " (setup wizard, step " + wizardStep + ")" : " (home)") : ""));
        }
        appProgress = null;
        dependencyProgress = null;
        dependencyButton = null;
        runtimeChain = null;
        runtimeDetail = null;
        runtimePercent = null;
        runtimePhases = null;
        updatesDetail = null;
        updatesPercent = null;
        updatesProgress = null;
        int offset = renderedScreen == screen ? scroll.getScrollY() : 0;
        // A re-render of the region screen keeps the address being typed where it was: text, cursor and focus.
        EditText typing = renderedScreen == Screen.REGION && screen == Screen.REGION ? addressField : null;
        boolean refocus = typing != null && typing.hasFocus();
        int selectionStart = typing == null ? 0 : typing.getSelectionStart();
        int selectionEnd = typing == null ? 0 : typing.getSelectionEnd();
        if (renderedScreen == Screen.REGION && screen != Screen.REGION) {
            commitAddress();
            SharedPreferences server = getSharedPreferences("public-server", MODE_PRIVATE);
            if (AddressDraft.dropped(addressDraft, server.getString("address", ""),
                    addressDraft != null && RuntimeState.origin(addressDraft.trim()) != null, server.getBoolean("enabled", false))) {
                // Leaving keeps the saved address; say so instead of dropping the typed one silently.
                LauncherLog.event("ui", "Typed server address not saved on leaving: not usable (" + addressDraft.trim().length() + " chars)");
                Toast.makeText(this, R.string.public_address_not_saved, Toast.LENGTH_LONG).show();
            }
            addressDraft = null;
            addressInsist = false;
        }
        addressField = null;
        content.removeAllViews();
        switch (screen) {
            case SETTINGS: renderSettings(); break;
            case ACCOUNT: renderAccount(); break;
            case REGION: renderRegion(); break;
            case CLIENT_CDN:
            case CLIENT_CHECK: renderClientManagement(); break;
            case DISPLAY: renderDisplay(); break;
            case LANGUAGE: renderDisplay(); break;
            case MOD: renderMod(); break;
            case DIAG: renderDiagnostics(); break;
            case EXPORT: renderExport(); break;
            case UNINSTALL: renderUninstall(); break;
            case UPDATES: renderUpdates(); break;
            case ONLINE: renderOnline(); break;
            case DEVELOPER:
                if (LauncherDebug.isEnabled(this)) renderDeveloper();
                else {
                    screen = Screen.SETTINGS;
                    renderSettings();
                }
                break;
            default:
                if (fullScreenWizard) renderWizard();
                else renderMain();
        }
        if (refocus && addressField != null) {
            int length = addressField.length();
            addressField.requestFocus();
            addressField.setSelection(Math.min(Math.max(selectionStart, 0), length), Math.min(Math.max(selectionEnd, 0), length));
        }
        if (renderedScreen != screen && UiKit.animationsEnabled(this)) {
            // Forward slides in from the right, back from the left, anything else only fades: the motion says which way
            // the user went.
            int depth = backStack.size();
            float from = renderedScreen == null || depth == renderedDepth ? 0f : w.dp(depth > renderedDepth ? 28 : -28);
            content.animate().cancel();
            content.setAlpha(0f);
            content.setTranslationX(from);
            content.animate().alpha(1f).translationX(0f).setDuration(200)
                .setInterpolator(new android.view.animation.DecelerateInterpolator(1.6f)).start();
        }
        Screen previousScreen = renderedScreen;
        renderedScreen = screen;
        renderedDepth = backStack.size();
        scroll.post(() -> { if (!destroyed) scroll.scrollTo(0, offset); });
        if (exploring) {
            if (previousScreen != null && previousScreen != screen) {
                focusHeading = true;
                focusKeys = null;
                focusIndex = -1;
            }
            restoreReadingPositionAfterLayout();
        } else if (pendingAnnouncement != null) {
            String spoken = pendingAnnouncement;
            pendingAnnouncement = null;
            pendingAnnouncementView = null;
            content.post(() -> { if (!destroyed) content.announceForAccessibility(spoken); });
        }
        trackState();
    }

    /** Whether TalkBack (or another touch-exploring screen reader) runs: only then is the reading position kept. */
    private boolean touchExploring() {
        android.view.accessibility.AccessibilityManager manager =
            getSystemService(android.view.accessibility.AccessibilityManager.class);
        return manager != null && manager.isEnabled() && manager.isTouchExplorationEnabled();
    }

    /**
     * Notes which view of the screen TalkBack is reading before render() rebuilds it. A position noted by an earlier
     * rebuild and not put back yet stays, since the views TalkBack was on are gone already.
     */
    private void rememberReadingPosition() {
        if (renderedScreen != screen) return;
        List<View> views = new ArrayList<>();
        collectViews(content, views);
        for (int index = 0; index < views.size(); index++) {
            android.view.accessibility.AccessibilityNodeInfo info = views.get(index).createAccessibilityNodeInfo();
            if (info == null) continue;
            boolean focused = info.isAccessibilityFocused();
            info.recycle();
            if (!focused) continue;
            focusKeys = accessibilityKeys(views);
            focusIndex = index;
            return;
        }
    }

    /**
     * Once the rebuilt screen is laid out, puts TalkBack back on the view it was reading (or, after a move to another
     * screen, on that screen's title), then speaks a status change. Only the newest rebuild does this.
     */
    private void restoreReadingPositionAfterLayout() {
        int generation = ++renderGeneration;
        content.getViewTreeObserver().addOnGlobalLayoutListener(new android.view.ViewTreeObserver.OnGlobalLayoutListener() {
            @Override public void onGlobalLayout() {
                content.getViewTreeObserver().removeOnGlobalLayoutListener(this);
                if (destroyed || generation != renderGeneration) return;
                List<View> views = new ArrayList<>();
                collectViews(content, views);
                View target = null;
                if (focusHeading) {
                    for (View view : views) {
                        if (view.isAccessibilityHeading()) {
                            target = view;
                            break;
                        }
                    }
                } else if (focusKeys != null) {
                    int index = ScreenRefresh.refocus(focusKeys, focusIndex, accessibilityKeys(views));
                    if (index >= 0) target = views.get(index);
                    else LauncherLog.event("a11y", "Reading position not found after the rebuild of " + screen);
                }
                focusHeading = false;
                focusKeys = null;
                focusIndex = -1;
                if (target != null) {
                    target.performAccessibilityAction(android.view.accessibility.AccessibilityNodeInfo.ACTION_ACCESSIBILITY_FOCUS, null);
                }
                String spoken = pendingAnnouncement;
                View shows = pendingAnnouncementView;
                pendingAnnouncement = null;
                pendingAnnouncementView = null;
                // The headline TalkBack was just put on is read anyway: no second time.
                if (spoken != null && target != shows) content.announceForAccessibility(spoken);
            }
        });
    }

    /** The shown views under {@code parent}, depth first, in the order TalkBack would walk them. */
    private static void collectViews(android.view.ViewGroup parent, List<View> views) {
        for (int index = 0; index < parent.getChildCount(); index++) {
            View child = parent.getChildAt(index);
            if (child.getVisibility() != View.VISIBLE) continue;
            views.add(child);
            if (child instanceof android.view.ViewGroup) collectViews((android.view.ViewGroup) child, views);
        }
    }

    /**
     * A key per view that survives a rebuild: its kind and what it says (a row says what its first text says). Kept in
     * memory only, never logged: it can hold account names.
     */
    private static List<String> accessibilityKeys(List<View> views) {
        List<String> keys = new ArrayList<>(views.size());
        for (View view : views) {
            StringBuilder key = new StringBuilder(view.getClass().getName()).append(':');
            CharSequence description = view.getContentDescription();
            if (description != null) key.append('d').append(description);
            else if (view instanceof TextView) key.append('t').append(((TextView) view).getText());
            else if (view instanceof android.view.ViewGroup) key.append('g').append(firstText((android.view.ViewGroup) view));
            keys.add(key.toString());
        }
        return keys;
    }

    private static CharSequence firstText(android.view.ViewGroup parent) {
        for (int index = 0; index < parent.getChildCount(); index++) {
            View child = parent.getChildAt(index);
            if (child.getVisibility() != View.VISIBLE) continue;
            if (child instanceof TextView && ((TextView) child).length() > 0) return ((TextView) child).getText();
            if (child instanceof android.view.ViewGroup) {
                CharSequence text = firstText((android.view.ViewGroup) child);
                if (text.length() > 0) return text;
            }
        }
        return "";
    }

    /**
     * What the screens show, in one string: a probe's refresh that finds it unchanged keeps the screen (see
     * ScreenRefresh.skip). Progress views that update in place (runtimeDetail, updatesDetail and the bars) are left out.
     */
    private String renderSignature() {
        long now = SystemClock.elapsedRealtime();
        return new ScreenRefresh.Signature()
            .add(screen).add(backStack.size()).add(fullScreenWizard).add(wizardStep).add(wizardBase).add(headlineRes())
            .add(updatePhase).add(updateStage).add(updateDetail).add(updateStepLabel)
            .add(playStep).add(startDeadline != 0).add(stopping).add(lastTimedOut).add(playAfterRestart).add(playAfterMods).add(modAuto)
            .add(onlineServices).add(serviceUp).add(runningSince == 0 ? -1 : (now - runningSince) / 60_000)
            .add(errorText).add(System.identityHashCode(errorText)).add(errorText != null && errorText == errorFixText)
            .add(errorFix).add(lastErrorCode).add(dependencyManualUrl).add(notice)
            .add(termuxStatusReady).add(termuxStatusAssumed).add(runtimeStatusInstalled).add(clientInstalled)
            .add(installAfterStatus).add(runtimeMetadataChecking).add(installWhenTermuxAnswers).add(batteryInstallPending)
            .add(playerSynced).add(playerSyncing).add(accountChanging).add(accountDeleting).add(maintenanceRequested)
            .add(playerNames).add(playerLabels).add(playerCurrent)
            .add(runtimeState.mode).add(runtimeState.address).add(runtimeState.databasePassword != null).add(vpnConnected)
            .add(appUpdating).add(availableTag).add(updateChecking).add(updateCheckFailed).add(appCheckFailed)
            .add(getSharedPreferences("app-update", MODE_PRIVATE).getBoolean("includePrereleases", false))
            .add(dependencyBusy).add(dependencyStatus).add(setupFailed).add(setupFinished).add(noClientDismissed)
            .add(selectedRegionIndex).add(modBusy).add(modRestoring).add(modTermuxSilent()).add(unBusy).add(unFilesDone)
            .add(modListState).add(modCatalog == null ? null : modCatalog.describe())
            .add(clientCdnApplying).add(clientCdnWorking).add(clientCdnProgress).add(clientCdnRateStale).add(distributionLoading)
            .add(clientAuditNotice).add(clientCdnNotice).add(clientAuditRegion).add(clientAuditPlan != null).add(clientAuditMissing)
            .add(clientCdnFreshRegion).add(localApkWorking).add(officialApkWorking).add(officialApkState().getInt("session", -1))
            .add(shizukuChecking).add(shizukuRunning).add(shizukuUnauthorized).add(shizukuNoAnswers).add(collectingClientLog)
            .add(exportPhase).add(exportStep)
            // Installs finish behind the installer's dialog without onStart: the buttons that wait on them must follow.
            .add(installed(Dependencies.Kind.SHIZUKU.packageName)).add(InstallResultReceiver.pending(this))
            .add(installed(TERMUX_PACKAGE)).add(packageDisabled(TERMUX_PACKAGE))
            // The selected game's build (its version shows on the home, settings, MOD and game screens) and the custom server.
            .add(selectedGameBuild()).add(customServer()).add(getSharedPreferences("public-server", MODE_PRIVATE).getString("address", ""))
            // The game connection card names the outbound proxy (or that it cannot be used).
            .add(outboundProxy())
            .add(onlineWanted()).add(onlineApplied()).add(onlineAsked).add(onlineAdding)
            .add(onlineSnapshot == null ? null : onlineSnapshot.code + onlineSnapshot.describe())
            .toString();
    }

    /** When the selected region's game was last installed or updated; -1 when it is not installed. */
    private long selectedGameBuild() {
        android.content.pm.PackageInfo game = gameInfo(clientPackage(selectedRegion()));
        return game == null ? -1 : game.lastUpdateTime;
    }

    private LinearLayout padded(float top) {
        LinearLayout box = w.column();
        box.setPadding(w.dp(Widgets.EDGE_DP), w.dp(top), w.dp(Widgets.EDGE_DP), w.dp(24));
        return box;
    }

    private void addSubScreenBar(CharSequence title) {
        content.addView(w.topBar(title, false, this::goBack, null, getString(R.string.back), null));
        addScreenError();
    }

    /**
     * The current error with its fix button, in one place for every sub-screen that does not draw it next to its own
     * action (see ScreenErrors): a failed update or a Termux problem is never invisible, and never shown twice.
     */
    private void addScreenError() {
        boolean addressError = errorFix == ErrorHints.Fix.SERVER_ADDRESS && errorText != null && errorText == errorFixText;
        if (errorText == null || !ScreenErrors.shared(screen.name(), addressError)) return;
        LinearLayout box = w.column();
        box.setPadding(w.dp(Widgets.EDGE_DP), w.dp(14), w.dp(Widgets.EDGE_DP), w.dp(14));
        // The same status line as the screens' cards: a dot in the problem colour, the message, its fix right under it.
        TextView error = w.addStatusLine(box, toneColor(StatusTone.BAD), errorText, pal.bad, 0);
        LinearLayout fixes = w.statusDetails();
        box.addView(fixes);
        addStatusFix(fixes, error);
        content.addView(box);
        content.addView(w.divider());
    }

    private boolean groupUp(int group) {
        if (onlineServices < 0) return false;
        if (group == 0) return serviceUp[0];
        if (group == 1) return serviceUp[1] && serviceUp[2];
        return serviceUp[3];
    }

    private int[] chainStates() {
        boolean starting = startDeadline != 0 && !stopping;
        int[] states = new int[DiagnosticsSummary.PART_NAMES.length];
        for (int group = 0; group < states.length; group++) {
            if (groupUp(group)) states[group] = UiKit.STATE_UP;
            else if (starting) states[group] = UiKit.STATE_BOOT;
            else if (lastTimedOut) states[group] = UiKit.STATE_BAD;
            else states[group] = UiKit.STATE_OFF;
        }
        return states;
    }

    /** The server parts in plain words, in the device's language: data, game server, connection. */
    private String[] chainNames() {
        String[] names = new String[DiagnosticsSummary.PART_NAMES.length];
        for (int part = 0; part < names.length; part++) names[part] = getString(DiagnosticsSummary.PART_NAMES[part]);
        return names;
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
        UiKit.Band band = new UiKit.Band(this, pal);
        band.setPadding(w.dp(Widgets.EDGE_DP), w.dp(22), w.dp(Widgets.EDGE_DP), w.dp(28));
        LinearLayout head = new LinearLayout(this);
        head.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout.LayoutParams headlineParams = w.params(0, Widgets.WRAP);
        headlineParams.weight = 1;
        int status = headlineRes();
        TextView headline = w.headline(getString(status));
        head.addView(headline, headlineParams);
        // A status change is spoken once (the rebuilt headline carries no live region, which would repeat it).
        if (ScreenRefresh.announce(shownHeadlineRes, status, renderedScreen == screen)) {
            pendingAnnouncement = getString(status);
            pendingAnnouncementView = headline;
            LauncherLog.event("a11y", "Status change announced: " + getResources().getResourceEntryName(shownHeadlineRes)
                + " -> " + getResources().getResourceEntryName(status));
        }
        shownHeadlineRes = status;
        boolean allUp = servicesReady();
        boolean updating = updatePhase != Phase.IDLE;
        if (updating && updatePhase == Phase.INSTALLING) {
            runtimePercent = w.text(ServerUpdateFlow.percent(updateFraction), 13, pal.sub);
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
            chain.set(chainNames(), chainStates());
        }
        band.addView(chain, w.params(Widgets.MATCH, Widgets.WRAP, 18, 0));
        addHomeFacts(band);
        String detail = null;
        int detailColor = pal.sub;
        if (updatePhase == Phase.INSTALLING) detail = updateDetail;
        else if (updatePhase != Phase.IDLE) detail = getString(R.string.checking_server);
        // The server update's last step: the MODs that are on are built again from its new files.
        else if (modBusy && modAuto) detail = getString(R.string.mods_updating);
        else if (errorText != null) {
            detail = errorText;
            detailColor = pal.bad;
        } else if (notice != null) detail = notice;
        if (detail != null) {
            TextView detailView = w.paragraph(detail, detailColor);
            if (updatePhase == Phase.INSTALLING) runtimeDetail = detailView;
            band.addView(detailView, w.params(Widgets.MATCH, Widgets.WRAP, 16, 0));
            if (detail == errorText) addErrorFix(band, detailView);
        }
        content.addView(band, w.cardParams());

        LinearLayout actions = w.actions();
        boolean busy = startDeadline != 0 || updatePhase != Phase.IDLE;
        HomeAction home = homeAction();
        Button primary = w.wide(UiKit.PRIMARY, getString(home.labelRes()), this::onPrimary);
        primary.setEnabled(home.enabled);
        actions.addView(primary);
        if (runtimeState.canStop(busy || accountDeleting || accountChanging || maintenanceRequested, playStep != 0, onlineServices)) {
            actions.addView(w.wide(UiKit.OUTLINE, getString(R.string.stop_server), this::stopServerByUser));
        }
        content.addView(actions);
        // Updates sit under the main button: they never push PLAY down, and their rows say what each one updates.
        int beforeUpdates = content.getChildCount();
        renderUpdateActions();
        if (content.getChildCount() > beforeUpdates) content.addView(w.divider(), beforeUpdates);

        String account = null;
        int index = playerNames.indexOf(playerCurrent);
        if (index >= 0 && index < playerLabels.size()) account = playerLabels.get(index);
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.set_account), account, pal.sub, w.chevronBox(),
            () -> go(Screen.ACCOUNT)));
        content.addView(w.divider());
        // The database tool needs this phone's server up and answering; until then the row says what to do.
        boolean dbTool = dbToolReady();
        LinearLayout data = w.row(getString(R.string.dbtool_title), dbTool ? null : getString(R.string.dbtool_needs_server), pal.sub,
            w.chevronBox(), !dbTool ? null : () -> DbToolAccess.open(this, runtimeState.databasePassword, DB_TOOL_REQUEST, () -> {
                errorText = getString(R.string.dbtool_unavailable);
                render();
            }));
        if (!dbTool) w.disabled(data);
        content.addView(data);
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.export_logs), null, pal.sub, w.iconBox(UiKit.Icon.TRAY, pal.sub),
            () -> go(Screen.EXPORT)));
        content.addView(w.divider());
        renderPinnedSettings();
    }

    /**
     * The home card's facts under the server's parts: the game PLAY opens (its icon, region and version, or that it is
     * missing), the custom server when one is on, and whether the game connection is on now.
     */
    private void addHomeFacts(LinearLayout band) {
        RegionProfile region = selectedRegion();
        android.content.pm.PackageInfo game = gameInfo(clientPackage(region));
        LinearLayout facts = w.column();
        LinearLayout gameRow = new LinearLayout(this);
        gameRow.setGravity(Gravity.CENTER_VERTICAL);
        android.graphics.drawable.Drawable drawable = game == null ? null : gameIcon(game);
        if (drawable != null) {
            android.widget.ImageView image = new android.widget.ImageView(this);
            android.graphics.drawable.Drawable.ConstantState state = drawable.getConstantState();
            image.setImageDrawable(state == null ? drawable : state.newDrawable(getResources()));
            image.setScaleType(android.widget.ImageView.ScaleType.FIT_CENTER);
            LinearLayout.LayoutParams iconParams = w.params(w.dp(20), w.dp(20));
            iconParams.rightMargin = w.dp(8);
            gameRow.addView(image, iconParams);
        }
        String line = gameLine(region, game);
        TextView gameText = w.caption(line);
        if (game == null) gameText.setTextColor(toneColor(StatusTone.ATTENTION));
        LinearLayout.LayoutParams textParams = w.params(0, Widgets.WRAP);
        textParams.weight = 1;
        gameRow.addView(gameText, textParams);
        // Read as one item that says what the line is about.
        gameText.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        gameRow.setContentDescription(getString(R.string.home_game, line));
        gameRow.setScreenReaderFocusable(true);
        facts.addView(gameRow);
        if (customServer()) {
            String address = getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "").trim();
            facts.addView(w.caption(address.isEmpty() ? getString(R.string.custom_server)
                : getString(R.string.custom_server) + " · " + address), w.params(Widgets.MATCH, Widgets.WRAP, 6, 0));
        }
        if (vpnConnected) {
            LinearLayout vpn = new LinearLayout(this);
            vpn.setGravity(Gravity.CENTER_VERTICAL);
            View dot = w.dot(pal.up);
            dot.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            LinearLayout.LayoutParams dotParams = w.params(w.dp(8), w.dp(8));
            dotParams.leftMargin = drawable != null ? w.dp(6) : 0;
            dotParams.rightMargin = w.dp(drawable != null ? 14 : 8);
            vpn.addView(dot, dotParams);
            LinearLayout.LayoutParams vpnText = w.params(0, Widgets.WRAP);
            vpnText.weight = 1;
            vpn.addView(w.caption(getString(R.string.home_vpn_on)), vpnText);
            facts.addView(vpn, w.params(Widgets.MATCH, Widgets.WRAP, 6, 0));
        }
        band.addView(facts, w.params(Widgets.MATCH, Widgets.WRAP, 16, 0));
    }

    private View thinBar(String key, float fraction) {
        UiKit.Progress bar = new UiKit.Progress(this, pal, 6);
        bar.set(key, fraction);
        if ("app".equals(key)) appProgress = bar;
        if ("dependency".equals(key)) dependencyProgress = bar;
        LinearLayout.LayoutParams params = w.params(Widgets.MATCH, w.dp(6), 4, 10);
        params.leftMargin = w.dp(Widgets.EDGE_DP);
        params.rightMargin = w.dp(Widgets.EDGE_DP);
        bar.setLayoutParams(params);
        return bar;
    }

    private void updateRuntimeProgress() {
        if (runtimeDetail != null) runtimeDetail.setText(updateDetail);
        if (runtimePercent != null) runtimePercent.setText(ServerUpdateFlow.percent(updateFraction));
        if (updatesDetail != null) updatesDetail.setText(updateDetail);
        if (updatesPercent != null) updatesPercent.setText(ServerUpdateFlow.percent(updateFraction));
        if (updatesProgress != null) updatesProgress.set("runtime", updateFraction);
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
        WizardView.State state = new WizardView.State();
        state.base = wizardBase;
        state.step = wizardStep;
        state.finished = setupFinished;
        state.installing = updatePhase != Phase.IDLE;
        state.failed = setupFailed;
        state.deviceUnsupported = errorText != null && errorText.startsWith(getString(R.string.err_device_abi));
        state.dependencyBusy = dependencyBusy;
        state.canInstallApp = canInstallAppUpdate();
        state.distributionLoading = distributionLoading;
        state.error = errorText != null;
        WizardView view = WizardView.of(state);
        LogDetail.changed("setup", "wizard-view", view.title + " " + view.primary + " " + view.primaryEnabled,
            "Setup screen: " + view.title + ", step " + view.stepNumber + ", main button " + view.primary
            + (view.primaryEnabled ? "" : " (disabled)"));
        int titleRes;
        CharSequence hint;
        switch (view.title) {
            case TERMUX: titleRes = R.string.wiz_t_termux; hint = getString(R.string.step_termux_missing_hint); break;
            case ALLOW: titleRes = R.string.wiz_t_allow; hint = getString(R.string.step_termux_permission_hint); break;
            case PASTE: titleRes = R.string.wiz_t_paste; hint = getString(R.string.step_termux_bootstrap_hint); break;
            case CONFIRM: titleRes = R.string.wiz_t_confirm; hint = getString(R.string.step_termux_confirm_hint); break;
            case SERVER: titleRes = R.string.wiz_t_server; hint = getString(R.string.step_runtime_hint); break;
            case READY: titleRes = R.string.wiz_t_ready; hint = getString(R.string.step_play_hint); break;
            case INSTALLING:
                titleRes = R.string.wiz_t_install;
                hint = updatePhase == Phase.INSTALLING ? updateDetail : getString(R.string.checking_server);
                break;
            case FAILED: titleRes = R.string.wiz_t_install_failed; hint = errorText == null ? "" : errorText; break;
            default: titleRes = R.string.wiz_t_noclient; hint = getString(R.string.step_no_client_hint); break;
        }
        boolean failedView = view.title == WizardView.Title.FAILED;

        // One card: which step this is, what it is called, what to do (or what went wrong), and the steps so far.
        UiKit.Band band = w.card();
        if (view.stepNumber > 0) band.addView(w.caption(getString(R.string.wiz_step_of, view.stepNumber, WizardView.STEPS)));
        band.addView(w.headline(getString(titleRes)), w.params(Widgets.MATCH, Widgets.WRAP, view.stepNumber > 0 ? 6 : 8, 0));
        TextView hintView;
        LinearLayout failure = null;
        if (failedView) {
            // What failed, as every screen's status line says it; its fix sits right under it.
            hintView = w.addStatusLine(band, toneColor(StatusTone.BAD), hint, pal.bad, 14);
            failure = w.statusDetails();
            band.addView(failure);
        } else {
            hintView = w.paragraph(hint, pal.sub);
            band.addView(hintView, w.params(Widgets.MATCH, Widgets.WRAP, 10, 0));
        }
        if (updatePhase == Phase.INSTALLING) runtimeDetail = hintView;
        UiKit.Chain chain = new UiKit.Chain(this, pal);
        if (updatePhase == Phase.INSTALLING) runtimeChain = chain;
        String[] names = {getString(R.string.wiz_seg_termux), getString(R.string.wiz_seg_allow), getString(R.string.wiz_seg_paste), getString(R.string.wiz_seg_server)};
        int currentState = view.current == StatusTone.WORKING ? UiKit.STATE_BOOT : view.current == StatusTone.BAD ? UiKit.STATE_BAD : UiKit.STATE_NOW;
        int[] states = new int[WizardView.STEPS];
        for (int segment = 0; segment < WizardView.STEPS; segment++) {
            states[segment] = segment < view.segment ? UiKit.STATE_UP : segment == view.segment ? currentState : UiKit.STATE_OFF;
        }
        float[] fills = {-1f, -1f, -1f, view.phases && updatePhase == Phase.INSTALLING ? updateFraction : -1f};
        chain.set(names, states, fills);
        band.addView(chain, w.params(Widgets.MATCH, Widgets.WRAP, 20, 0));
        content.addView(band, w.cardParams());

        LinearLayout body = w.actions();
        if (view.phases) {
            runtimePhases = body;
            String[] phases = {getString(R.string.wiz_ph_prepare), getString(R.string.wiz_ph_ubuntu), getString(R.string.wiz_ph_system),
                getString(R.string.wiz_ph_python), getString(R.string.wiz_ph_deploy)};
            for (int phase = 0; phase < phases.length; phase++) {
                int phaseState = installPhase < 0 ? UiKit.STATE_OFF : phase < installPhase ? UiKit.STATE_UP : phase == installPhase ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                body.addView(phaseRow(phases[phase], phaseState));
            }
        } else if (view.primary == WizardView.Primary.GET_STARTED) {
            body.addView(w.wide(UiKit.PRIMARY, getString(R.string.wiz_start), () -> {
                setupFinished = false;
                notice = null;
                refreshWizard();
                HomeAction home = homeAction();
                LauncherLog.event("play", "Get started: home action " + home + (home.playsOnGetStarted() ? "; playing now" : "; screen closed only"));
                // The same path as the home PLAY button, so the player does not have to press PLAY again.
                if (home.playsOnGetStarted() && screen == Screen.MAIN && !fullScreenWizard) onPrimary();
            }));
        } else if (failedView) {
            // The fix the message names (Free up space, Fix in Termux, Allow...), and a long press copies the error.
            addStatusFix(failure, hintView);
            if (view.primary == WizardView.Primary.RETRY) {
                body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_retry), () -> {
                    setupFailed = false;
                    errorText = null;
                    requestRuntimeUpdateByUser();
                }));
            }
            body.addView(w.wide(UiKit.OUTLINE, getString(R.string.export_logs), () -> go(Screen.EXPORT)));
        } else {
            if (view.command) {
                TextView command = w.mono(SetupFlow.BOOTSTRAP_COMMAND, 11, pal.sub);
                command.setPadding(w.dp(12), w.dp(10), w.dp(12), w.dp(10));
                command.setBackground(UiKit.rect(pal.tonal, w.dp(pal.asc ? 2 : 6), 0, 0));
                // The button copies it; TalkBack says what the box is instead of spelling out the command.
                command.setContentDescription(getString(R.string.wiz_command_label));
                body.addView(command, w.params(Widgets.MATCH, Widgets.WRAP, 0, 14));
            }
            boolean checking = wizardStep == SetupFlow.Step.CHECKING;
            String label = dependencyBusy ? dependencyStatus
                : checking ? getString(wizardStep.labelRes)
                : wizardStep == SetupFlow.Step.NO_CLIENT ? getString(distributionLoading ? R.string.progress_check : R.string.wiz_download_game)
                : stripNumber(getString(wizardStep.labelRes));
            Button primary = w.wide(UiKit.PRIMARY, label, this::onWizard);
            if (dependencyBusy) dependencyButton = primary;
            primary.setEnabled(view.primaryEnabled);
            body.addView(primary);
            if (view.dependencyBar) body.addView(thinBar("dependency", dependencyFraction), w.params(Widgets.MATCH, w.dp(6), 0, 10));
            else if (view.stepError) {
                // A failed download or permission step says why right under the button that retries it.
                TextView error = w.addStatusLine(body, toneColor(StatusTone.BAD), errorText, pal.bad, 6);
                LinearLayout fixes = w.statusDetails();
                body.addView(fixes);
                addStatusFix(fixes, error);
            }
            if (view.recopy) {
                body.addView(w.wide(UiKit.OUTLINE, getString(R.string.wiz_recopy), this::copyBootstrap), w.params(Widgets.MATCH, Widgets.WRAP, 6, 10));
            }
            if (view.skip) {
                Button skip = w.link(getString(R.string.skip_setup), () -> {
                    if (wizardBase == SetupFlow.Step.NO_CLIENT) noClientDismissed = true;
                    else getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", true).apply();
                    refreshWizard();
                });
                LinearLayout.LayoutParams skipParams = w.params(Widgets.WRAP, Widgets.WRAP, 6, 0);
                skipParams.gravity = Gravity.CENTER_HORIZONTAL;
                body.addView(skip, skipParams);
            }
        }
        // Every setup screen can send its logs, not only the failed install: a stuck step is reported from where it is.
        if (!view.exportButton) {
            Button export = w.link(getString(R.string.export_logs), () -> go(Screen.EXPORT));
            export.setTextSize(13);
            export.setTextColor(pal.sub);
            LinearLayout.LayoutParams exportParams = w.params(Widgets.WRAP, Widgets.WRAP, 2, 0);
            exportParams.gravity = Gravity.CENTER_HORIZONTAL;
            body.addView(export, exportParams);
        }
        content.addView(body);
    }

    /**
     * The current error's fix under a status line (in a card, or under a button): addErrorFix gives its button a bottom
     * margin for a list, so here it sits right under the message instead.
     */
    private void addStatusFix(LinearLayout lines, TextView status) {
        // addErrorFix speaks a new error once; a live region on the rebuilt line would speak it again.
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_NONE);
        int before = lines.getChildCount();
        addErrorFix(lines, status);
        if (lines.getChildCount() > before && lines.getChildAt(before) instanceof Button) {
            LinearLayout.LayoutParams params = (LinearLayout.LayoutParams) lines.getChildAt(before).getLayoutParams();
            params.topMargin = w.dp(10);
            params.bottomMargin = 0;
        }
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
        TextView name = w.text(label, 15, state == UiKit.STATE_OFF ? pal.sub : pal.ink);
        name.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(name, params);
        // The mark's colour is the state; TalkBack reads it in words.
        row.setContentDescription(ProgressSteps.describe(label, getString(ProgressSteps.stateWord(state))));
        row.setScreenReaderFocusable(true);
        return row;
    }

    private SharedPreferences homeShortcuts() {
        SharedPreferences prefs = getSharedPreferences("home-shortcuts", MODE_PRIVATE);
        String previous = Screen.CLIENT_CDN.name();
        if (prefs.contains(previous)) {
            SharedPreferences.Editor edit = prefs.edit().remove(previous);
            if (prefs.getBoolean(previous, false)) edit.putBoolean(Screen.CLIENT_CHECK.name(), true);
            edit.apply();
        }
        return prefs;
    }

    private void renderPinnedSettings() {
        LinearLayout panel = w.column();
        fillPinnedSettings(panel);
        content.addView(panel);
    }

    private void fillPinnedSettings(LinearLayout panel) {
        panel.removeAllViews();
        SharedPreferences prefs = homeShortcuts();
        for (HomeSetting setting : HomeSetting.values()) {
            if (setting == HomeSetting.DEVELOPER && !LauncherDebug.isEnabled(this)) continue;
            if (!prefs.getBoolean(setting.screen.name(), false)) continue;
            View row = w.row(getString(setting.title), null, pal.sub, w.chevronBox(),
                () -> go(setting.screen));
            panel.addView(shortcutSwipe(setting, row, true, () -> fillPinnedSettings(panel)));
            panel.addView(w.divider());
        }
    }

    /** A settings row with what it is set to (or what needs the user there, in {@code detailColor}). */
    private View settingShortcut(HomeSetting setting, CharSequence detail, int detailColor) {
        FrameLayout slot = new FrameLayout(this);
        fillSettingShortcut(slot, setting, detail, detailColor);
        return slot;
    }

    private void fillSettingShortcut(FrameLayout slot, HomeSetting setting, CharSequence detail, int detailColor) {
        boolean pinned = homeShortcuts().getBoolean(setting.screen.name(), false);
        View trailing = pinned ? w.trailingGroup(w.dot(pal.brand), w.chevronBox()) : w.chevronBox();
        View row = w.row(getString(setting.title), detail, detailColor, trailing, () -> go(setting.screen));
        slot.removeAllViews();
        slot.addView(shortcutSwipe(setting, row, pinned, () -> fillSettingShortcut(slot, setting, detail, detailColor)),
            new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.WRAP));
    }

    private View shortcutSwipe(HomeSetting setting, View row, boolean pinned, Runnable refresh) {
        return new SwipeRow(this, pal, w, row,
            getString(pinned ? R.string.home_shortcut_remove : R.string.home_shortcut_add), null, () -> {
                homeShortcuts().edit().putBoolean(setting.screen.name(), !pinned).apply();
                row.post(() -> {
                    if (!destroyed && row.isAttachedToWindow()) refresh.run();
                });
            }, true);
    }

    private void renderSettings() {
        addSubScreenBar(getString(R.string.settings));
        content.addView(w.section(getString(R.string.settings_game_group)));
        content.addView(w.divider());
        RegionProfile region = selectedRegion();
        content.addView(settingShortcut(HomeSetting.FILES, clientFilesSummary(),
            toneText(SummaryTone.files(region.name.equals(clientCdnApplying), gameInfo(clientPackage(region)) != null))));
        content.addView(w.divider());
        // From what was applied, never from the switches alone: a switch only saves a choice.
        ModSelection.Applied applied = appliedMods();
        List<String> enabled = new ArrayList<>();
        for (String id : applied.mods) enabled.add(modName(id));
        boolean modsOlder = !modBusy && modsOutdated(applied);
        String modSummary = modBusy ? getString(modRestoring ? R.string.restoring : modAuto ? R.string.mods_updating : R.string.building)
            : applied.notApplied ? getString(R.string.mods_not_applied) : modsOlder ? getString(R.string.mods_outdated)
            : enabled.isEmpty() ? null : String.join(" · ", enabled);
        content.addView(settingShortcut(HomeSetting.MODS, modSummary, toneText(SummaryTone.mods(modBusy, applied.notApplied || modsOlder))));

        content.addView(w.divider());
        content.addView(w.section(getString(R.string.settings_connection_group)));
        content.addView(w.divider());
        String destination = region.name;
        if (customServer()) destination += " · " + getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "");
        content.addView(settingShortcut(HomeSetting.CONNECTION, destination, pal.sub));
        content.addView(w.divider());
        content.addView(settingShortcut(HomeSetting.ONLINE, getString(onlineWanted() ? R.string.online_setting_on : R.string.online_setting_off), pal.sub));

        content.addView(w.divider());
        content.addView(w.section(getString(R.string.settings_launcher_group)));
        content.addView(w.divider());
        content.addView(settingShortcut(HomeSetting.DISPLAY, themeLabel(Palette.theme(this)) + " · " + languageLabel(), pal.sub));
        content.addView(w.divider());
        content.addView(settingShortcut(HomeSetting.UPDATES, updateSummary(), toneText(SummaryTone.updates(updatesView()))));
        content.addView(w.divider());
        // The server's state as the home screen's headline says it: the place to look when it is not running.
        content.addView(settingShortcut(HomeSetting.DIAGNOSTICS, getString(headlineRes()), toneText(SummaryTone.server(
            updatePhase != Phase.IDLE || startDeadline != 0, lastTimedOut, onlineServices < 0, servicesReady(),
            onlineServices > 0 && !remoteStopped()))));
        if (LauncherDebug.isEnabled(this)) {
            content.addView(w.divider());
            content.addView(settingShortcut(HomeSetting.DEVELOPER, LauncherDebug.patchOrigin(this), pal.boot));
        }
        content.addView(w.divider());
        LinearLayout hint = padded(12);
        hint.addView(w.paragraph(getString(R.string.home_shortcut_hint), pal.sub));
        content.addView(hint);
    }

    /** The game management row's second line: the selected game and its version, or what its files job does now. */
    private String clientFilesSummary() {
        RegionProfile region = selectedRegion();
        if (region.name.equals(clientCdnApplying)) {
            return getString(clientCdnOperation == null ? R.string.client_cdn_applying : "repair".equals(clientCdnOperation)
                ? R.string.client_audit_repairing : R.string.client_audit_checking, region.name);
        }
        return gameLine(region, gameInfo(clientPackage(region)));
    }

    private String updateSummary() {
        if (appUpdating) return getString(R.string.downloading);
        if (InstallResultReceiver.pending(this)) return getString(R.string.progress_install);
        if (updatePhase == Phase.INSTALLING) return updateDetail;
        if (runtimeMetadataChecking || updatePhase != Phase.IDLE) return getString(R.string.checking_server);
        if (modBusy && modAuto) return getString(R.string.mods_updating);
        if (updateChecking) return getString(R.string.progress_check);
        if (availableTag != null) return getString(R.string.update_available, UpdateChecker.versionOfTag(availableTag), currentVersion());
        if (runtimeOutdated()) return getString(R.string.update_server);
        if (updateCheckFailed) return getString(R.string.update_check_failed);
        return getString(updateChecked ? R.string.up_to_date : R.string.update_unchecked);
    }

    /** The update screen's state; the settings row colours its summary by the same answer. */
    private UpdatesView updatesView() {
        UpdatesView.State state = new UpdatesView.State();
        state.appDownloading = appUpdating;
        state.installPending = InstallResultReceiver.pending(this);
        state.serverInstalling = updatePhase == Phase.INSTALLING;
        state.serverBusy = updatePhase != Phase.IDLE;
        state.checking = updateChecking || runtimeMetadataChecking;
        state.appAvailable = availableTag != null;
        state.serverOutdated = runtimeOutdated();
        state.checkFailed = updateCheckFailed;
        state.checked = updateChecked;
        return UpdatesView.of(state);
    }

    private boolean canInstallAppUpdate() {
        return !appUpdating && !dependencyBusy && !officialApkWorking && !localApkWorking
            && officialApkState().getInt("session", -1) < 0 && !InstallResultReceiver.pending(this);
    }

    private void renderUpdateActions() {
        if (availableTag != null) {
            int label = appUpdating ? R.string.downloading : InstallResultReceiver.pending(this) ? R.string.progress_install : R.string.update_action;
            Button action = w.small(getString(label), this::installAppUpdate);
            action.setEnabled(canInstallAppUpdate());
            content.addView(w.row(getString(R.string.update_available, UpdateChecker.versionOfTag(availableTag), currentVersion()), null, pal.sub, action, null));
        }
        if (appUpdating) content.addView(thinBar("app", appFraction));
        if (runtimeOutdated() && updatePhase == Phase.IDLE) content.addView(serverUpdateRow());
    }

    /** The server update as a row: what it updates to, the published revision, and its own small button. */
    private View serverUpdateRow() {
        Button action = w.small(getString(runtimeMetadataChecking ? R.string.checking_server : R.string.update_action), this::requestRuntimeUpdateByUser);
        action.setEnabled(canRequestRuntimeUpdate());
        UpdateChecker.ServerBuild build = cachedServerBuild();
        String revision = build == null ? null : getString(R.string.server_revision, build.commit.substring(0, 12));
        return w.row(getString(R.string.update_server), revision, pal.sub, action, null);
    }

    /** Whether the server update can start now; a MOD change builds with the server's files, so it waits for its answer. */
    private boolean canRequestRuntimeUpdate() {
        return playStep == 0 && !runtimeMetadataChecking && !batteryInstallPending && !runtimeUpdateWaits();
    }

    /** Other work that keeps the server update from starting (ServerUpdateFlow.waitsForOtherWork). */
    private boolean runtimeUpdateWaits() {
        return ServerUpdateFlow.waitsForOtherWork(startDeadline != 0, unBusy != 0, maintenanceRequested, accountChanging, modBusy,
            clientCdnApplying != null);
    }

    private void renderUpdates() {
        addSubScreenBar(getString(R.string.set_update));
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        String runtime = setup.getString("runtimeVersion", "");
        String appVersion = currentVersion();
        String version = runtime.isEmpty() || runtime.equals(appVersion) ? appVersion : appVersion + " · " + runtime;
        String revision = setup.getString("serverRevision", "");
        if (revision.matches("[0-9a-f]{40}")) version += " · " + getString(R.string.server_revision, revision.substring(0, 12));
        UpdatesView view = updatesView();
        LogDetail.changed("update", "updates-view", view.status + " " + view.primary + " " + view.serverRow,
            "Update screen: " + view.status + ", main button " + view.primary + (view.serverRow ? ", server update row" : ""));

        // One card: the installed versions and the update state, with a running server update's step, percent and bar.
        UiKit.Band card = w.card();
        card.addView(w.cardTitle("Infinite Loop"));
        TextView versionLabel = w.caption(version);
        versionLabel.setSoundEffectsEnabled(false);
        versionLabel.setOnClickListener(v -> onUpdateVersionTapped(v));
        card.addView(versionLabel, w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        String status;
        switch (view.status) {
            case DOWNLOADING: status = getString(R.string.downloading); break;
            case INSTALLING: status = getString(R.string.progress_install); break;
            case UPDATING_SERVER: status = getString(R.string.st_updating); break;
            case CHECKING: status = getString(runtimeMetadataChecking ? R.string.checking_server : R.string.progress_check); break;
            case APP_AVAILABLE: status = getString(R.string.update_available, UpdateChecker.versionOfTag(availableTag), appVersion); break;
            case SERVER_AVAILABLE: status = getString(R.string.update_server); break;
            case CHECK_FAILED: status = getString(R.string.update_check_failed); break;
            case UP_TO_DATE: status = getString(R.string.up_to_date); break;
            default: status = getString(R.string.update_unchecked);
        }
        w.addStatusLine(card, toneColor(view.tone), status, toneTitle(view.tone), 18);
        LinearLayout lines = w.statusDetails();
        card.addView(lines);
        if (updatePhase == Phase.INSTALLING) {
            // The same step and percent as the home screen, kept current by updateRuntimeProgress.
            LinearLayout line = new LinearLayout(this);
            line.setGravity(Gravity.CENTER_VERTICAL);
            LinearLayout.LayoutParams textParams = w.params(0, Widgets.WRAP);
            textParams.weight = 1;
            updatesDetail = w.paragraph(updateDetail, pal.sub);
            line.addView(updatesDetail, textParams);
            updatesPercent = w.text(ServerUpdateFlow.percent(updateFraction), 14, pal.sub);
            updatesPercent.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            LinearLayout.LayoutParams percentParams = w.params(Widgets.WRAP, Widgets.WRAP);
            percentParams.leftMargin = w.dp(12);
            line.addView(updatesPercent, percentParams);
            lines.addView(line, w.params(Widgets.MATCH, Widgets.WRAP, 6, 0));
            updatesProgress = new UiKit.Progress(this, pal, 6);
            updatesProgress.set("runtime", updateFraction);
            updatesProgress.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            lines.addView(updatesProgress, w.params(Widgets.MATCH, w.dp(6), 12, 0));
        }
        if (updatePhase == Phase.IDLE && modBusy && modAuto) w.statusDetail(lines, modProgressPhase == 0 ? getString(R.string.mods_updating)
            : getString(R.string.mod_progress_phase, getString(modProgressPhase)), pal.sub);
        long lastSuccess = getSharedPreferences("app-update", MODE_PRIVATE).getLong("lastSuccess", 0);
        if (lastSuccess > 0) w.statusDetail(lines, getString(R.string.update_last_success,
            java.text.DateFormat.getDateTimeInstance().format(new Date(lastSuccess))), pal.sub);
        content.addView(card, w.cardParams());

        SharedPreferences updatePreferences = getSharedPreferences("app-update", MODE_PRIVATE);
        LinearLayout prereleaseRow = w.toggleRow(getString(R.string.update_prereleases), getString(R.string.update_prereleases_note),
            updatePreferences.getBoolean("includePrereleases", false), enabled -> {
                updatePreferences.edit().putBoolean("includePrereleases", enabled)
                    .remove("availableTag").remove("lastAppCheck").remove("lastSuccess").apply();
                availableTag = null;
                lastUpdateCheckAt = 0;
                updateChecked = false;
                checkUpdates(true);
            });
        prereleaseRow.setEnabled(!updateChecking && !appUpdating && !InstallResultReceiver.pending(this));
        content.addView(prereleaseRow);

        // The one main button: the launcher's update, else the server's, else a check; the check stays as a quiet link.
        LinearLayout actions = w.actions();
        boolean canCheck = !updateChecking && !appUpdating && !runtimeMetadataChecking && updatePhase == Phase.IDLE;
        if (view.primary == UpdatesView.Action.APP_UPDATE) {
            int label = appUpdating ? R.string.downloading : InstallResultReceiver.pending(this) ? R.string.progress_install : R.string.update_action;
            Button update = w.wide(UiKit.PRIMARY, getString(label), this::installAppUpdate);
            update.setEnabled(canInstallAppUpdate());
            actions.addView(update);
            if (appUpdating) actions.addView(thinBar("app", appFraction), w.params(Widgets.MATCH, w.dp(6), 2, 12));
        } else if (view.primary == UpdatesView.Action.SERVER_UPDATE) {
            Button update = w.wide(UiKit.PRIMARY, getString(runtimeMetadataChecking ? R.string.checking_server : R.string.update_action),
                this::requestRuntimeUpdateByUser);
            update.setEnabled(canRequestRuntimeUpdate());
            actions.addView(update);
        } else {
            Button check = w.wide(UiKit.PRIMARY, getString(R.string.settings_check_updates), () -> checkUpdates(true));
            check.setEnabled(canCheck);
            actions.addView(check);
        }
        if (view.checkLink) {
            Button check = w.wide(UiKit.LINK, getString(R.string.settings_check_updates), () -> checkUpdates(true));
            check.setEnabled(canCheck);
            actions.addView(check);
        }
        content.addView(actions);
        if (view.serverRow) {
            content.addView(w.divider());
            content.addView(serverUpdateRow());
            content.addView(w.divider());
        }
    }

    private String outboundProxy() {
        return OutboundProxy.normalize(getSharedPreferences("outbound-proxy", MODE_PRIVATE).getString("url", ""));
    }

    /**
     * Whether the running stack was started with the proxy now saved. A changed proxy then counts as not ready, so the
     * next PLAY restarts the server with it instead of the user having to remember a restart.
     */
    private boolean outboundProxyApplied() {
        SharedPreferences saved = getSharedPreferences("outbound-proxy", MODE_PRIVATE);
        if (!saved.contains("applied")) return true;
        return saved.getString("applied", "").equals(outboundProxy());
    }

    private void showOutboundProxyDialog() {
        LinearLayout body = w.column();
        TextView note = w.paragraph(getString(R.string.outbound_proxy_note), pal.sub);
        note.setPadding(0, w.dp(12), 0, w.dp(12));
        body.addView(note);
        EditText field = accountField(getString(R.string.outbound_proxy_hint));
        // The note above names the field for TalkBack; a content description would replace the typed address.
        field.setId(View.generateViewId());
        note.setLabelFor(field.getId());
        field.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        field.setText(getSharedPreferences("outbound-proxy", MODE_PRIVATE).getString("url", ""));
        body.addView(field);
        showDialog(getString(R.string.outbound_proxy), body, getString(R.string.outbound_save), () -> {
            String value = OutboundProxy.normalize(field.getText().toString());
            if (value == null) {
                field.setError(getString(R.string.outbound_proxy_invalid));
                return false;
            }
            getSharedPreferences("outbound-proxy", MODE_PRIVATE).edit().putString("url", value).apply();
            render();
            return true;
        }, true, pal.ink);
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

    private record ClientProgress(int label, int done, int total, long received, long bytes, long rate, long eta) { }

    private String clientCdnJob;
    private ClientProgress clientCdnProgress;
    private long clientCdnProgressUpdated;
    private boolean clientCdnRateStale;
    private long clientCdnProgressRequested;
    private final Runnable clientCdnProgressPoll = this::pollClientCdnProgress;
    private String clientCdnWorking;
    private boolean distributionLoading;
    private record ClientNotice(String region, String message, boolean error, ErrorHints.Fix fix) { }

    private ClientNotice clientCdnNotice;
    private ClientNotice clientAuditNotice;
    private String clientCdnApplying;
    private String pendingCdnApply;
    private String pendingCdnOperation;
    private String clientCdnOperation;
    private String clientCdnFreshRegion;
    private String clientAuditRegion;
    private String clientAuditPlan;
    private long clientAuditBytes;
    /** Missing files the check that made {@link #clientAuditPlan} found. */
    private int clientAuditMissing;
    private String gameIconKey;
    private android.graphics.drawable.Drawable gameIcon;

    private SharedPreferences clientCdnPrefs() {
        return getSharedPreferences("official-cdn", MODE_PRIVATE);
    }

    private int startupRegion(int saved) {
        String[] names = new String[REGIONS.length];
        for (int index = 0; index < REGIONS.length; index++) names[index] = REGIONS[index].name;
        return ClientPackages.startupRegion(names, installedClients(), saved,
            android.content.res.Resources.getSystem().getConfiguration().getLocales().get(0));
    }

    private void renderClientManagement() {
        addSubScreenBar(getString(R.string.client_manage_title));
        RegionProfile region = selectedRegion();
        android.content.pm.PackageInfo game = gameInfo(clientPackage(region));
        boolean installedGame = game != null;
        ClientFilesGate.Reason gate = clientFilesGate();
        // The pre-download counts as running from its first step (reading the official information) on.
        String running = region.name.equals(clientCdnApplying)
            ? (clientCdnOperation == null ? ClientFilesView.UPDATE : clientCdnOperation)
            : region.name.equals(clientCdnWorking) ? ClientFilesView.UPDATE : null;
        boolean repairPlan = clientAuditPlan != null && region.name.equals(clientAuditRegion);
        ClientNotice notice = clientAuditNotice != null && region.name.equals(clientAuditNotice.region()) ? clientAuditNotice : null;
        ClientFilesView.LastCheck last = lastClientCheck(region.name, game);
        ClientFilesView view = ClientFilesView.of(installedGame, gate, running, repairPlan, notice != null && notice.error(), last);
        LogDetail.changed("client", "files-view", region.name + " " + view.status + " " + view.primary + " " + view.primaryEnabled,
            "Game management for " + region.name + ": " + view.status + ", main button " + view.primary
            + (view.primaryEnabled ? "" : " (disabled, gate " + gate + ", wait " + view.wait + ")"));

        // One card says which game this is and the state of its files; the one main button follows it.
        UiKit.Band band = w.card();
        band.addView(gameHeader(region, game));
        addClientFilesStatus(band, region, view, notice, last);
        content.addView(band, w.cardParams());

        LinearLayout actions = w.actions();
        if (view.primary == ClientFilesView.Action.GET_GAME) {
            Button get = w.wide(UiKit.PRIMARY, getString(distributionLoading ? R.string.progress_check : R.string.home_get_game),
                () -> openClientDistribution(region));
            get.setEnabled(!distributionLoading);
            actions.addView(get);
        } else if (view.primary != ClientFilesView.Action.NONE) {
            boolean repair = view.primary == ClientFilesView.Action.REPAIR;
            Button next = w.wide(UiKit.PRIMARY, getString(repair ? R.string.client_audit_repair : R.string.client_manage_quick),
                () -> runClientCdn(region, repair ? "repair" : "quick"));
            next.setEnabled(view.primaryEnabled);
            actions.addView(next);
        }
        if (view.deepCheckShown) {
            Button deep = w.wide(UiKit.LINK, getString(R.string.client_manage_deep), () -> runClientCdn(region, "check"));
            deep.setEnabled(view.deepCheckEnabled);
            actions.addView(deep);
        }
        if (view.wait != ClientFilesView.Wait.NONE) {
            TextView wait = w.paragraph(getString(view.wait == ClientFilesView.Wait.PRELOAD
                ? R.string.client_files_wait_preload : R.string.client_files_wait), pal.sub);
            wait.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            actions.addView(wait, w.params(Widgets.MATCH, Widgets.WRAP, 2, 0));
        } else if (installedGame) {
            addClientFilesReason(actions, gate);
        }
        if (actions.getChildCount() > 0) content.addView(actions);

        if (installedGame) {
            content.addView(w.divider());
            content.addView(w.section(getString(R.string.client_manage_updates, region.name)));
            LinearLayout updates = padded(4);
            addPreloadStatus(updates, region);
            Button update = w.wide(UiKit.TONAL, getString(R.string.client_manage_preload_start), () -> fetchClientCdn(region));
            update.setEnabled(gate == ClientFilesGate.Reason.READY && officialApkState().getInt("session", -1) < 0);
            updates.addView(update);
            content.addView(updates);
        }

        // The game app itself: quieter rows, each saying why it waits when it cannot be used now.
        if (installedGame) {
            content.addView(w.divider());
            content.addView(w.section(getString(R.string.client_manage_app)));
            content.addView(w.divider());
            content.addView(clientAppRow(getString(R.string.client_cdn_open), getString(distributionLoading
                ? R.string.progress_check : R.string.client_manage_download_hint), !distributionLoading,
                () -> openClientDistribution(region)));
            content.addView(w.divider());
        }
        if (LauncherDebug.isEnabled(this)) {
            boolean canSelectApk = clientCdnApplying == null && clientCdnWorking == null && !officialApkWorking && !localApkWorking
                && !appUpdating && !dependencyBusy && officialApkState().getInt("session", -1) < 0 && !InstallResultReceiver.pending(this);
            String apkWait = getString(R.string.client_manage_app_wait);
            content.addView(w.divider());
            content.addView(clientAppRow(getString(R.string.local_apk_patch), localApkWorking ? getString(R.string.local_apk_preparing)
                : canSelectApk ? getString(R.string.client_manage_local_hint) : apkWait, canSelectApk,
                () -> chooseGameApks(clientPackage(region), true)));
            content.addView(w.divider());
            content.addView(clientAppRow(getString(R.string.official_apk_restore), canSelectApk
                ? getString(R.string.client_manage_official_hint) : apkWait, canSelectApk,
                () -> chooseGameApks(clientPackage(region), false)));
            content.addView(w.divider());
        }
        content.addView(w.space(24));
        scheduleClientCdnProgress();
    }

    /** The selected region's game as Android has it installed, or null. */
    private android.content.pm.PackageInfo gameInfo(String packageName) {
        try {
            return getPackageManager().getPackageInfo(packageName, 0);
        } catch (PackageManager.NameNotFoundException missing) {
            return null;
        }
    }

    /** The game's own icon, read once per installed build (a rebuild during a download happens every few seconds). */
    private android.graphics.drawable.Drawable gameIcon(android.content.pm.PackageInfo game) {
        String key = game.packageName + "@" + game.lastUpdateTime;
        if (!key.equals(gameIconKey)) {
            gameIconKey = key;
            try {
                gameIcon = game.applicationInfo == null ? null : getPackageManager().getApplicationIcon(game.applicationInfo);
            } catch (RuntimeException error) {
                logThrowable("client", "The game's icon could not be read", error);
                gameIcon = null;
            }
        }
        return gameIcon;
    }

    /** The selected game in one line: its region and version, or that it is not installed. */
    private String gameLine(RegionProfile region, android.content.pm.PackageInfo game) {
        if (game == null) return region.name + " · " + getString(R.string.region_not_installed);
        String version = game.versionName == null ? "" : game.versionName.trim();
        return version.isEmpty() ? region.name : getString(R.string.client_manage_version, region.name, version);
    }

    /** A status dot's colour: one colour per tone on every screen. */
    private int toneColor(StatusTone tone) {
        switch (tone) {
            case GOOD: return pal.up;
            case ATTENTION: case WORKING: return pal.boot;
            case BAD: return pal.bad;
            default: return pal.sub;
        }
    }

    /** A card's status line text: in the problem colour when it failed, else the normal text colour, on every screen. */
    private int toneTitle(StatusTone tone) {
        return tone == StatusTone.BAD ? pal.bad : pal.ink;
    }

    /** A row's second line: coloured only when it needs the user, failed, or runs as it should; quiet otherwise. */
    private int toneText(StatusTone tone) {
        return tone == StatusTone.WORKING || tone == StatusTone.NEUTRAL ? pal.sub : toneColor(tone);
    }

    /** Which game this screen is about: its icon and name as installed, its region and version, or that it is missing. */
    private View gameHeader(RegionProfile region, android.content.pm.PackageInfo game) {
        LinearLayout head = new LinearLayout(this);
        head.setGravity(Gravity.CENTER_VERTICAL);
        android.graphics.drawable.Drawable drawable = game == null ? null : gameIcon(game);
        View icon;
        if (drawable != null) {
            android.widget.ImageView image = new android.widget.ImageView(this);
            // A copy per rebuild: one drawable is never shared by the old view and the new one.
            android.graphics.drawable.Drawable.ConstantState state = drawable.getConstantState();
            image.setImageDrawable(state == null ? drawable : state.newDrawable(getResources()));
            image.setScaleType(android.widget.ImageView.ScaleType.FIT_CENTER);
            icon = image;
        } else {
            icon = w.iconBox(UiKit.Icon.TRAY, pal.sub);
            icon.setBackground(UiKit.rect(pal.tonal, w.dp(pal.asc ? 2 : 12), pal.rule, w.dp(1)));
        }
        icon.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        head.addView(icon, w.params(w.dp(48), w.dp(48)));
        LinearLayout texts = w.column();
        CharSequence name = null;
        if (game != null && game.applicationInfo != null) {
            try {
                name = getPackageManager().getApplicationLabel(game.applicationInfo);
            } catch (RuntimeException error) {
                logThrowable("client", "The game's name could not be read", error);
            }
        }
        if (name == null || name.toString().trim().isEmpty()) name = getString(R.string.client_manage_region_game, region.name);
        texts.addView(w.cardTitle(name));
        TextView line = w.caption(gameLine(region, game));
        line.setSoundEffectsEnabled(false);
        line.setOnClickListener(v -> onVersionLineTapped(v));
        texts.addView(line, w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        LinearLayout.LayoutParams textParams = w.params(0, Widgets.WRAP);
        textParams.weight = 1;
        textParams.leftMargin = w.dp(14);
        head.addView(texts, textParams);
        return head;
    }

    private final LauncherDebug.TapTracker updateDebugTaps = new LauncherDebug.TapTracker();
    private Toast devTapToast;

    private void showDevTapToast(CharSequence message, int duration) {
        if (devTapToast != null) devTapToast.cancel();
        devTapToast = Toast.makeText(this, message, duration);
        devTapToast.show();
    }

    private void playDevTapFeedback(View view) {
        android.media.AudioManager audio = (android.media.AudioManager) getSystemService(AUDIO_SERVICE);
        if (audio != null) audio.playSoundEffect(android.media.AudioManager.FX_KEY_CLICK, 1.0f);
        if (view != null) view.performHapticFeedback(android.view.HapticFeedbackConstants.KEYBOARD_TAP);
    }

    private void onUpdateVersionTapped(View view) {
        playDevTapFeedback(view);
        LauncherDebug.TapResult result = updateDebugTaps.tap(
            android.os.SystemClock.elapsedRealtime(), LauncherDebug.isEnabled(this));
        if (result.outcome == LauncherDebug.TapOutcome.REMAINING) {
            showDevTapToast(getString(R.string.dev_taps_remaining, result.remaining), Toast.LENGTH_SHORT);
            return;
        }
        if (result.outcome == LauncherDebug.TapOutcome.ENABLED) {
            LauncherDebug.setEnabled(this, true);
            LauncherLog.event("dev", "Launcher developer mode enabled");
            showDevTapToast(getString(R.string.dev_mode_enabled), Toast.LENGTH_LONG);
            render();
        } else if (result.outcome == LauncherDebug.TapOutcome.DISABLED) {
            LauncherDebug.setEnabled(this, false);
            LauncherLog.event("dev", "Launcher developer mode disabled");
            showDevTapToast(getString(R.string.dev_mode_disabled), Toast.LENGTH_LONG);
            render();
        }
    }

    private void renderDeveloper() {
        addSubScreenBar(getString(R.string.dev_options_title));
        RegionProfile region = selectedRegion();
        String pkg = clientPackage(region);
        android.content.pm.PackageInfo game = gameInfo(pkg);
        String origin = LauncherDebug.patchOrigin(this);
        boolean canSelectApk = clientCdnApplying == null && clientCdnWorking == null && !officialApkWorking && !localApkWorking
            && !appUpdating && !dependencyBusy && officialApkState().getInt("session", -1) < 0 && !InstallResultReceiver.pending(this);

        UiKit.Band summary = w.card();
        summary.addView(w.cardTitle(getString(R.string.dev_options_title)));
        summary.addView(w.caption(getString(R.string.dev_summary_line, currentVersion(), region.name, origin)),
            w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        w.addStatusLine(summary, pal.boot, getString(R.string.dev_mode_active), pal.ink, 14);
        content.addView(summary, w.cardParams());

        content.addView(w.section(getString(R.string.dev_section_patch)));
        content.addView(w.divider());
        String patchMode = LauncherDebug.patchMode(this);
        String patchModeLabel = LauncherDebug.PATCH_MODE_NATIVE.equals(patchMode)
            ? getString(R.string.dev_patch_mode_native)
            : getString(R.string.dev_patch_mode_offline);
        content.addView(w.row(getString(R.string.dev_patch_mode), patchModeLabel, pal.sub, w.chevronBox(), () -> {
            String next = LauncherDebug.PATCH_MODE_NATIVE.equals(LauncherDebug.patchMode(this))
                ? LauncherDebug.PATCH_MODE_OFFLINE
                : LauncherDebug.PATCH_MODE_NATIVE;
            LauncherDebug.setPatchMode(this, next);
            render();
        }));
        content.addView(w.divider());
        content.addView(clientAppRow(getString(R.string.dev_redtide_patch),
            localApkWorking ? getString(R.string.local_apk_preparing)
                : canSelectApk ? getString(R.string.dev_redtide_patch_desc, region.name, origin)
                : getString(R.string.client_manage_app_wait),
            canSelectApk, () -> chooseGameApks(pkg, true)));
        content.addView(w.divider());
        content.addView(clientAppRow(getString(R.string.official_apk_restore),
            canSelectApk ? getString(R.string.client_manage_official_hint) : getString(R.string.client_manage_app_wait),
            canSelectApk, () -> chooseGameApks(pkg, false)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_inspect_apk), getString(R.string.dev_inspect_apk_desc),
            pal.sub, w.chevronBox(), this::pickApkForInspection));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_export_game_apk),
            game == null ? getString(R.string.region_not_installed) : pkg,
            pal.sub, w.chevronBox(), () -> exportInstalledGameApksUi(pkg)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_patch_origin), origin, pal.sub, w.chevronBox(), this::showPatchOriginDialog));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.dev_apk_debuggable), getString(R.string.dev_apk_debuggable_desc),
            LocalSdkApk.debugModeEnabled(this), enabled -> {
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("localDebugMode", enabled).apply();
                Toast.makeText(this, enabled ? R.string.debug_mode_enabled : R.string.debug_mode_disabled, Toast.LENGTH_SHORT).show();
            }));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_local_signer), getString(R.string.dev_local_signer_desc),
            pal.sub, w.chevronBox(), this::showLocalSignerDialog));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_diag_signer), getString(R.string.dev_diag_signer_desc),
            pal.sub, w.chevronBox(), () -> openSafely(new Intent(this, DiagnosticSignerActivity.class))));

        content.addView(w.divider());
        content.addView(w.section(getString(R.string.dev_section_runtime)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_port_health), getString(R.string.dev_port_health_desc),
            pal.sub, w.chevronBox(), this::showPortHealthDialog));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.dev_relay_trace), getString(R.string.dev_relay_trace_desc),
            LauncherDebug.relayTrace(this), enabled -> LauncherDebug.setRelayTrace(this, enabled)));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.dev_relay_https), getString(R.string.dev_relay_https_desc),
            LauncherDebug.relayHttps(this), enabled -> LauncherDebug.setRelayHttps(this, enabled)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_vpn_status), DeveloperTools.vpnSummary(),
            pal.sub, w.chevronBox(), () -> {
                stopRelayVpn();
                Toast.makeText(this, R.string.dev_done, Toast.LENGTH_SHORT).show();
                render();
            }));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.start_server), getString(headlineRes()), pal.sub, w.chevronBox(),
            () -> runTermuxStack(false)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.stop_server), getString(R.string.dev_stop_server_desc), pal.sub, w.chevronBox(),
            () -> runTermuxStack(true)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_restart_server), getString(R.string.dev_restart_server_desc), pal.sub, w.chevronBox(),
            () -> restartServer(false)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.settings_check_updates), updateSummary(), pal.sub, w.chevronBox(),
            () -> {
                checkUpdates(true);
                Toast.makeText(this, R.string.progress_check, Toast.LENGTH_SHORT).show();
            }));
        content.addView(w.divider());
        String repoOverride = LauncherDebug.updateRepoOverride(this);
        content.addView(w.row(getString(R.string.dev_update_repo),
            repoOverride.isEmpty() ? getString(R.string.update_repository) : repoOverride,
            pal.sub, w.chevronBox(), this::showUpdateRepoDialog));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_reload_mods), getString(R.string.dev_reload_mods_desc), pal.sub, w.chevronBox(),
            () -> {
                maybeRefreshMods();
                Toast.makeText(this, R.string.dev_done, Toast.LENGTH_SHORT).show();
            }));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_open_dbtool), getString(R.string.dev_open_dbtool_desc), pal.sub, w.chevronBox(),
            () -> startActivityForResult(new Intent(this, DbToolActivity.class), DB_TOOL_REQUEST)));

        content.addView(w.divider());
        content.addView(w.section(getString(R.string.dev_section_tools)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_log_viewer), getString(R.string.dev_log_viewer_desc),
            pal.sub, w.chevronBox(), this::showLogPickerDialog));
        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.dev_verbose_logs), getString(R.string.dev_verbose_logs_desc),
            LauncherDebug.verboseLogging(this), enabled -> LauncherDebug.setVerboseLogging(this, enabled)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_snapshot),
            game == null ? pkg : pkg + " (" + game.versionName + ")", pal.sub, w.chevronBox(), this::showDeveloperSnapshot));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_prefs_dump), getString(R.string.dev_prefs_dump_desc),
            pal.sub, w.chevronBox(), this::showPrefsDumpDialog));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_reset_flags), getString(R.string.dev_reset_flags_desc),
            pal.sub, w.chevronBox(), this::confirmResetFlagsDialog));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_adb_commands), LauncherDebugCommand.ACTION, pal.sub, w.chevronBox(),
            this::showAdbCommandsDialog));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_clear_cache), getString(R.string.dev_clear_cache_desc), pal.sub, w.chevronBox(),
            () -> {
                int removed = LauncherDebugReceiver.clearLauncherCache(this);
                Toast.makeText(this, getString(R.string.dev_cache_cleared, removed), Toast.LENGTH_SHORT).show();
            }));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.dev_abandon_install),
            String.valueOf(officialApkState().getInt("session", -1)), pal.sub, w.chevronBox(),
            () -> {
                int session = officialApkState().getInt("session", -1);
                if (session >= 0) OfficialApkInstaller.abandon(this, session);
                officialApkState().edit().remove("session").remove("staged").apply();
                Toast.makeText(this, R.string.dev_done, Toast.LENGTH_SHORT).show();
                render();
            }));
        content.addView(w.divider());
        LinearLayout actions = w.actions();
        actions.addView(w.wide(UiKit.TONAL, getString(R.string.dev_disable_mode), () -> {
            LauncherDebug.setEnabled(this, false);
            Toast.makeText(this, R.string.dev_mode_disabled, Toast.LENGTH_LONG).show();
            screen = Screen.SETTINGS;
            render();
        }));
        content.addView(actions);
        content.addView(w.space(24));
    }

    private String updateRepository() {
        String override = LauncherDebug.updateRepoOverride(this);
        return override.isEmpty() ? getString(R.string.update_repository) : override;
    }

    private void pickApkForInspection() {
        Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("*/*");
        try {
            startActivityForResult(picker, DEV_INSPECT_APK_REQUEST);
        } catch (ActivityNotFoundException ignored) {
            Toast.makeText(this, R.string.dev_action_failed, Toast.LENGTH_SHORT).show();
        }
    }

    private void inspectPickedApk(Uri uri) {
        if (uri == null) return;
        Toast.makeText(this, R.string.step_checking, Toast.LENGTH_SHORT).show();
        executeIfActive(updateExecutor, () -> {
            File temp = null;
            try {
                temp = File.createTempFile("dev-inspect-", ".apk", getCacheDir());
                try (InputStream in = getContentResolver().openInputStream(uri);
                     java.io.FileOutputStream out = new java.io.FileOutputStream(temp)) {
                    if (in == null) throw new IOException("Cannot open APK");
                    byte[] buf = new byte[64 * 1024];
                    for (int n; (n = in.read(buf)) != -1; ) out.write(buf, 0, n);
                }
                DeveloperTools.ApkInspection result = DeveloperTools.inspectApk(temp);
                String text = result.toSummary();
                postIfActive(() -> showCopyableDialog(getString(R.string.dev_inspect_apk), text));
            } catch (Exception error) {
                String msg = ErrorHints.describe(error);
                postIfActive(() -> showCopyableDialog(getString(R.string.dev_inspect_apk), msg));
            } finally {
                if (temp != null) temp.delete();
            }
        });
    }

    private void exportInstalledGameApksUi(String pkg) {
        Toast.makeText(this, R.string.step_busy, Toast.LENGTH_SHORT).show();
        executeIfActive(updateExecutor, () -> {
            try {
                DeveloperTools.ExportResult res = DeveloperTools.exportInstalledGameApks(getApplicationContext(), pkg);
                StringBuilder sb = new StringBuilder();
                sb.append("dir=").append(res.directory.getAbsolutePath()).append('\n');
                sb.append("files=").append(res.files.size()).append(" bytes=").append(res.totalBytes);
                for (File f : res.files) sb.append('\n').append(f.getName()).append(" (").append(f.length()).append(" B)");
                String text = sb.toString();
                postIfActive(() -> showCopyableDialog(getString(R.string.dev_export_game_apk), text));
            } catch (Exception error) {
                String msg = ErrorHints.describe(error);
                postIfActive(() -> showCopyableDialog(getString(R.string.dev_export_game_apk), msg));
            }
        });
    }

    private void showLocalSignerDialog() {
        String sha = DeveloperTools.localSignerSha256();
        String text = sha.isEmpty() ? "unavailable" : sha;
        TextView body = w.mono(text, 12, pal.ink);
        body.setTextIsSelectable(true);
        showDialog(getString(R.string.dev_local_signer), body, getString(R.string.dev_reset_signer), () -> {
            executeIfActive(updateExecutor, () -> {
                try {
                    LocalSdkApk.resetKey();
                    String next = DeveloperTools.localSignerSha256();
                    postIfActive(() -> {
                        Toast.makeText(this, R.string.dev_done, Toast.LENGTH_SHORT).show();
                        showCopyableDialog(getString(R.string.dev_local_signer), next);
                    });
                } catch (Exception error) {
                    postIfActive(() -> Toast.makeText(this, ErrorHints.describe(error), Toast.LENGTH_LONG).show());
                }
            });
            return true;
        }, true, pal.bad, false);
    }

    private void showPortHealthDialog() {
        Toast.makeText(this, R.string.step_checking, Toast.LENGTH_SHORT).show();
        executeIfActive(updateExecutor, () -> {
            var probes = DeveloperTools.checkLocalPorts();
            String text = DeveloperTools.formatPortProbes(probes) + "\nvpn -> " + DeveloperTools.vpnSummary();
            postIfActive(() -> showCopyableDialog(getString(R.string.dev_port_health), text));
        });
    }

    private void showUpdateRepoDialog() {
        android.widget.EditText field = new android.widget.EditText(this);
        field.setText(LauncherDebug.updateRepoOverride(this));
        field.setSingleLine(true);
        field.setTextColor(pal.ink);
        field.setHint(getString(R.string.update_repository));
        showDialog(getString(R.string.dev_update_repo), field, getString(R.string.ok), () -> {
            String value = field.getText() == null ? "" : field.getText().toString().trim();
            if (!LauncherDebug.setUpdateRepoOverride(this, value)) {
                Toast.makeText(this, R.string.dev_invalid_repo, Toast.LENGTH_SHORT).show();
                return false;
            }
            availableTag = null;
            updateChecked = false;
            render();
            return true;
        }, true, pal.brand);
    }

    private void showLogPickerDialog() {
        LinearLayout list = w.column();
        for (String name : DeveloperTools.LOG_NAMES) {
            list.addView(w.row(name, null, pal.sub, w.chevronBox(), () -> showLogTail(name)));
            list.addView(w.divider());
        }
        showDialog(getString(R.string.dev_log_viewer), list, getString(R.string.ok), () -> true, true, pal.brand, false);
    }

    private void showLogTail(String logName) {
        executeIfActive(updateExecutor, () -> {
            String text;
            try {
                text = DeveloperTools.tailLog(getApplicationContext(), logName, 120);
                if (text.isEmpty()) text = "(empty)";
            } catch (Exception error) {
                text = ErrorHints.describe(error);
            }
            String finalText = text;
            postIfActive(() -> showCopyableDialog(logName, finalText));
        });
    }

    private void showPrefsDumpDialog() {
        String text;
        try {
            text = DeveloperTools.dumpPreferences(this).toString(2);
        } catch (Exception error) {
            text = ErrorHints.describe(error);
        }
        showCopyableDialog(getString(R.string.dev_prefs_dump), text);
    }

    private void confirmResetFlagsDialog() {
        showDialog(getString(R.string.dev_reset_flags), getString(R.string.dev_reset_flags_confirm),
            getString(R.string.ok), () -> {
                LauncherDebug.resetLauncherFlags(this);
                availableTag = null;
                updateChecked = false;
                Toast.makeText(this, R.string.dev_done, Toast.LENGTH_SHORT).show();
                render();
            }, true, true);
    }

    private void showCopyableDialog(CharSequence title, String text) {
        TextView body = w.mono(text, 11, pal.ink);
        body.setTextIsSelectable(true);
        showDialog(title, body, getString(R.string.dev_copy), () -> {
            ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
            clipboard.setPrimaryClip(ClipData.newPlainText(title, text));
            Toast.makeText(this, R.string.dev_copied, Toast.LENGTH_SHORT).show();
            return true;
        }, true, pal.brand, false);
    }

    private void showPatchOriginDialog() {
        android.widget.EditText field = new android.widget.EditText(this);
        field.setText(LauncherDebug.patchOrigin(this));
        field.setSingleLine(true);
        field.setTextColor(pal.ink);
        field.setHint(LauncherDebug.DEFAULT_ORIGIN);
        showDialog(getString(R.string.dev_patch_origin), field, getString(R.string.ok), () -> {
            String value = field.getText() == null ? "" : field.getText().toString().trim();
            if (value.isEmpty()) {
                LauncherDebug.resetPatchOrigin(this);
                render();
                return true;
            }
            if (!LauncherDebug.setPatchOrigin(this, value)) {
                Toast.makeText(this, R.string.dev_invalid_origin, Toast.LENGTH_SHORT).show();
                return false;
            }
            render();
            return true;
        }, true, pal.brand);
    }

    private String buildDeveloperSnapshot() {
        RegionProfile region = selectedRegion();
        String pkg = clientPackage(region);
        android.content.pm.PackageInfo game = gameInfo(pkg);
        String signer = OfficialApkInstaller.installedSigner(this, pkg);
        StringBuilder sb = new StringBuilder();
        sb.append("launcher=").append(currentVersion()).append('\n');
        sb.append("region=").append(region.name).append(" pkg=").append(pkg).append('\n');
        sb.append("gameVersion=").append(game == null ? "not_installed" : game.versionName + " (" + game.getLongVersionCode() + ")").append('\n');
        sb.append("gameSigner=").append(signer.isEmpty() ? "none" : signer).append('\n');
        sb.append("localSignerMatch=").append(OfficialApkInstaller.matchesLocalSigner(signer)).append('\n');
        sb.append("patchOrigin=").append(LauncherDebug.patchOrigin(this)).append('\n');
        sb.append("apkDebuggable=").append(LocalSdkApk.debugModeEnabled(this)).append('\n');
        sb.append("runtimeMode=").append(runtimeState.mode).append(" vpn=").append(GameProxyVpnService.isConnected()).append('\n');
        sb.append("pendingInstallSession=").append(officialApkState().getInt("session", -1)).append('\n');
        sb.append("adbAction=").append(LauncherDebugCommand.ACTION);
        return sb.toString();
    }

    private void showDeveloperSnapshot() {
        String text = buildDeveloperSnapshot();
        TextView body = w.mono(text, 12, pal.ink);
        body.setTextIsSelectable(true);
        showDialog(getString(R.string.dev_snapshot), body, getString(R.string.dev_copy), () -> {
            ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
            clipboard.setPrimaryClip(ClipData.newPlainText("Cradle debug snapshot", text));
            Toast.makeText(this, R.string.dev_copied, Toast.LENGTH_SHORT).show();
            return true;
        }, true, pal.brand, false);
    }

    private void showAdbCommandsDialog() {
        String text = LauncherDebugCommand.adbHelpText();
        TextView body = w.mono(text, 11, pal.ink);
        body.setTextIsSelectable(true);
        showDialog(getString(R.string.dev_adb_commands), body, getString(R.string.dev_copy), () -> {
            ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
            clipboard.setPrimaryClip(ClipData.newPlainText("Cradle ADB commands", text));
            Toast.makeText(this, R.string.dev_copied, Toast.LENGTH_SHORT).show();
            return true;
        }, true, pal.brand, false);
    }

    private void handleDebugIntent(Intent intent) {
        if (!LauncherDebug.isEnabled(this)) return;
        String cmd = LauncherDebugCommand.extractInternalCommand(intent);
        if (cmd == null) return;
        LauncherLog.event("dev", "ADB command: " + cmd);
        switch (cmd) {
            case LauncherDebugCommand.CMD_OPEN: {
                String target = LauncherDebugCommand.normalizeScreen(intent.getStringExtra(LauncherDebugCommand.EXTRA_SCREEN));
                if (target != null) {
                    try {
                        screen = Screen.valueOf(target);
                        render();
                    } catch (IllegalArgumentException ignored) { }
                }
                break;
            }
            case LauncherDebugCommand.CMD_START_SERVER:
                runTermuxStack(false);
                break;
            case LauncherDebugCommand.CMD_STOP_SERVER:
                runTermuxStack(true);
                break;
            case LauncherDebugCommand.CMD_PLAY:
                onPrimary();
                break;
            case LauncherDebugCommand.CMD_CHECK_UPDATES:
                checkUpdates(true);
                break;
            case LauncherDebugCommand.CMD_RELOAD_MODS:
                maybeRefreshMods();
                break;
            case LauncherDebugCommand.CMD_REFRESH_STATE:
                render();
                break;
            case LauncherDebugCommand.CMD_LOCAL_PATCH:
            case LauncherDebugCommand.CMD_RESTORE_OFFICIAL: {
                String regionName = LauncherDebugCommand.normalizeRegion(intent.getStringExtra(LauncherDebugCommand.EXTRA_REGION));
                RegionProfile region = selectedRegion();
                if (regionName != null) {
                    for (RegionProfile candidate : REGIONS) {
                        if (regionName.equals(candidate.name)) {
                            region = candidate;
                            break;
                        }
                    }
                }
                chooseGameApks(clientPackage(region), LauncherDebugCommand.CMD_LOCAL_PATCH.equals(cmd));
                break;
            }
            case LauncherDebugCommand.CMD_DUMP_LOGS:
                android.util.Log.i("CradleDebug", buildDeveloperSnapshot());
                break;
            default:
                break;
        }
    }

    private int debugTapCount;
    private long debugTapWindowStart;

    private void onVersionLineTapped(View view) {
        playDevTapFeedback(view);
        long now = android.os.SystemClock.elapsedRealtime();
        if (now - debugTapWindowStart > 3000) {
            debugTapCount = 0;
            debugTapWindowStart = now;
        }
        if (++debugTapCount < 7) return;
        debugTapCount = 0;
        boolean enabled = LocalSdkApk.toggleDebugMode(this);
        showDevTapToast(getString(enabled ? R.string.debug_mode_enabled : R.string.debug_mode_disabled), Toast.LENGTH_LONG);
    }

    /**
     * The state of the game's files under its name: a coloured dot and one line saying what was found (or the running
     * job with its progress), then what it means and when it was found.
     */
    private void addClientFilesStatus(LinearLayout band, RegionProfile region, ClientFilesView view, ClientNotice notice,
                                      ClientFilesView.LastCheck last) {
        LinearLayout block = w.column();
        band.addView(block, w.params(Widgets.MATCH, Widgets.WRAP, 18, 0));
        if (view.status == ClientFilesView.Status.CHECKING || view.status == ClientFilesView.Status.REPAIRING) {
            addClientProgress(block, getString(view.status == ClientFilesView.Status.CHECKING
                ? R.string.client_audit_checking : R.string.client_audit_repairing, region.name), clientCdnProgress);
            return;
        }
        String title;
        List<String> details = new ArrayList<>();
        String size = android.text.format.Formatter.formatFileSize(this, clientAuditBytes);
        boolean repairPlan = view.primary == ClientFilesView.Action.REPAIR;
        switch (view.status) {
            case NOT_INSTALLED:
                title = getString(R.string.client_files_get_game);
                break;
            case COMPLETE:
                title = getString(R.string.client_manage_complete);
                break;
            case MISSING:
                title = getString(R.string.client_manage_missing, repairPlan ? clientAuditMissing : last == null ? 0 : last.count);
                if (repairPlan) details.add(getString(R.string.client_audit_repair_size, size));
                break;
            case REPAIRED:
                title = getString(R.string.client_audit_repaired, last == null ? 0 : last.count);
                details.add(getString(R.string.client_files_confirm));
                break;
            case PROBLEM:
                title = notice.message();
                if (repairPlan) details.add(getString(R.string.client_audit_repair_size, size));
                break;
            default:
                title = getString(R.string.client_files_unchecked);
                details.add(getString(R.string.client_manage_check_help));
        }
        // A check's extra findings (or a page that could not be opened) stay under the status until the next job starts.
        if (notice != null && view.status != ClientFilesView.Status.PROBLEM) details.add(notice.message());
        if (last != null && (view.status == ClientFilesView.Status.COMPLETE || view.status == ClientFilesView.Status.MISSING)) {
            details.add(getString(R.string.client_files_checked_at, android.text.format.DateUtils.formatDateTime(this, last.at,
                android.text.format.DateUtils.FORMAT_SHOW_DATE | android.text.format.DateUtils.FORMAT_SHOW_TIME
                    | android.text.format.DateUtils.FORMAT_ABBREV_MONTH)));
        }
        boolean bad = view.status == ClientFilesView.Status.PROBLEM
            || (notice != null && notice.error() && view.status == ClientFilesView.Status.NOT_INSTALLED);
        w.addStatusLine(block, toneColor(view.tone), title, toneTitle(view.tone), 0);
        LinearLayout lines = w.statusDetails();
        block.addView(lines);
        for (String detail : details) {
            boolean error = bad && notice != null && detail.equals(notice.message());
            w.statusDetail(lines, detail, error ? pal.bad : pal.sub);
        }
        if (notice != null && notice.error() && notice.fix() != ErrorHints.Fix.NONE) {
            ErrorHints.Fix fix = notice.fix();
            lines.addView(w.small(getString(fixLabel(fix)), () -> runFix(fix)), w.params(Widgets.WRAP, Widgets.WRAP, 10, 0));
        }
    }

    /** The pre-download's own state: its running step, its last message, or what it does. */
    private void addPreloadStatus(LinearLayout panel, RegionProfile region) {
        boolean applying = clientCdnApplying != null && region.name.equals(clientCdnApplying) && clientCdnOperation == null;
        boolean fetching = region.name.equals(clientCdnWorking);
        ClientNotice notice = clientCdnNotice != null && region.name.equals(clientCdnNotice.region()) ? clientCdnNotice : null;
        if (applying || fetching) {
            LinearLayout block = w.column();
            addClientProgress(block, getString(applying ? R.string.client_cdn_applying : R.string.client_cdn_loading, region.name),
                applying ? clientCdnProgress : null);
            panel.addView(block, w.params(Widgets.MATCH, Widgets.WRAP, 0, 14));
        } else if (notice != null) {
            TextView message = w.paragraph(notice.message(), notice.error() ? pal.bad : pal.ink);
            message.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            panel.addView(message, w.params(Widgets.MATCH, Widgets.WRAP, 0, 12));
            if (notice.error() && notice.fix() != ErrorHints.Fix.NONE) {
                ErrorHints.Fix fix = notice.fix();
                panel.addView(w.small(getString(fixLabel(fix)), () -> runFix(fix)), w.params(Widgets.WRAP, Widgets.WRAP, 0, 12));
            }
        } else {
            panel.addView(w.paragraph(getString(R.string.client_manage_update_help), pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 0, 12));
        }
        SharedPreferences prefs = clientCdnPrefs();
        String prefix = region.name + ".";
        String live = prefs.getString(prefix + "live", "");
        if (region.name.equals(clientCdnFreshRegion) && !live.isEmpty()) {
            String unavailable = getString(R.string.client_cdn_unavailable);
            panel.addView(w.paragraph(getString(R.string.client_cdn_summary, live,
                prefs.getString(prefix + "preload", unavailable), prefs.getString(prefix + "launch", unavailable)),
                pal.ink), w.params(Widgets.MATCH, Widgets.WRAP, 0, 12));
        }
    }

    /**
     * A running game-files job: what it does with its percent, the step with its counts, the bytes, speed and time left
     * while downloading, and the bar. {@code latest} null: the job has not reported yet (the bar moves without a share).
     */
    private void addClientProgress(LinearLayout panel, String title, ClientProgress latest) {
        float fraction = latest == null ? -1f
            : ClientFilesView.fraction(latest.done(), latest.total(), latest.received(), latest.bytes());
        LinearLayout line = new LinearLayout(this);
        line.setGravity(Gravity.CENTER_VERTICAL);
        TextView status = w.text(title, 16, pal.ink);
        status.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        status.setLineSpacing(0, 1.2f);
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        LinearLayout.LayoutParams statusParams = w.params(0, Widgets.WRAP);
        statusParams.weight = 1;
        line.addView(status, statusParams);
        String percent = ClientFilesView.percent(fraction);
        if (!percent.isEmpty()) {
            TextView share = w.text(percent, 14, pal.sub);
            share.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            LinearLayout.LayoutParams shareParams = w.params(Widgets.WRAP, Widgets.WRAP);
            shareParams.leftMargin = w.dp(12);
            line.addView(share, shareParams);
        }
        panel.addView(line);
        if (latest != null) {
            String phase = getString(latest.label());
            String step = latest.total() > 0
                ? getString(R.string.client_manage_progress_count, phase, latest.done(), latest.total()) : phase;
            if (latest.bytes() > 0 && latest.label() == R.string.client_manage_progress_download) {
                String transfer = getString(R.string.client_cdn_transfer_measuring);
                if (latest.rate() > 0 && !clientCdnRateStale) {
                    long remaining = latest.bytes() - latest.received();
                    long seconds = latest.eta() > 0 ? latest.eta() : (remaining + latest.rate() - 1) / latest.rate();
                    transfer = getString(R.string.client_cdn_transfer_rate,
                        android.text.format.Formatter.formatShortFileSize(this, latest.rate()),
                        android.text.format.DateUtils.formatElapsedTime(seconds));
                }
                step += "\n" + getString(R.string.client_cdn_transfer_bytes,
                    android.text.format.Formatter.formatShortFileSize(this, latest.received()),
                    android.text.format.Formatter.formatShortFileSize(this, latest.bytes())) + "\n" + transfer;
            }
            panel.addView(w.paragraph(step, pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 6, 0));
        }
        UiKit.Progress bar = new UiKit.Progress(this, pal, 6);
        bar.set("client-files", fraction);
        bar.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        panel.addView(bar, w.params(Widgets.MATCH, w.dp(6), 12, 0));
    }

    /** A game-app row: what it does underneath, dimmed with the reason while it cannot be used. */
    private View clientAppRow(String title, String sub, boolean enabled, Runnable click) {
        LinearLayout row = w.row(title, sub, pal.sub, w.chevronBox(), click);
        return enabled ? row : w.disabled(row);
    }

    /** The answer of the last check or repair kept for the installed build of {@code region}'s game, or null. */
    private ClientFilesView.LastCheck lastClientCheck(String region, android.content.pm.PackageInfo game) {
        if (game == null) return null;
        SharedPreferences prefs = clientCdnPrefs();
        String key = region + ".files.";
        return ClientFilesView.LastCheck.restore(prefs.getString(key + "result", null), prefs.getInt(key + "count", -1),
            prefs.getLong(key + "at", 0), prefs.getLong(key + "game", 0), game.lastUpdateTime);
    }

    /** Keeps a check's or repair's answer with the installed build of the game; {@code result} null forgets it. */
    private void keepClientCheck(String region, ClientFilesView.LastCheck.Result result, int count) {
        String key = region + ".files.";
        android.content.pm.PackageInfo game = null;
        for (RegionProfile profile : REGIONS) if (profile.name.equals(region)) game = gameInfo(clientPackage(profile));
        SharedPreferences.Editor edit = clientCdnPrefs().edit();
        if (result == null || game == null) {
            edit.remove(key + "result").remove(key + "count").remove(key + "at").remove(key + "game").apply();
            LauncherLog.event("client", "Files answer of " + region + " forgotten" + (game == null ? " (game not installed)" : ""));
            return;
        }
        edit.putString(key + "result", ClientFilesView.LastCheck.stored(result)).putInt(key + "count", count)
            .putLong(key + "at", System.currentTimeMillis()).putLong(key + "game", game.lastUpdateTime).apply();
        LauncherLog.event("client", "Files answer of " + region + " kept: " + result + " " + count);
    }

    private SharedPreferences officialApkState() {
        return getSharedPreferences("official-apk", MODE_PRIVATE);
    }

    /** Whether the game-files buttons can run now; the same answer enables them and guards the command. */
    private ClientFilesGate.Reason clientFilesGate() {
        boolean termuxInstalled = installed(TERMUX_PACKAGE);
        return ClientFilesGate.check(clientCdnApplying != null || clientCdnWorking != null,
            officialApkWorking || officialApkState().getInt("session", -1) >= 0 || modBusy || updatePhase != Phase.IDLE || startDeadline != 0 || unBusy != 0,
            termuxInstalled, termuxInstalled && packageDisabled(TERMUX_PACKAGE), termuxStatusReady && runtimeStatusInstalled);
    }

    /** Why the game-files buttons are disabled, in one line under them, with the button that fixes it when there is one. */
    private void addClientFilesReason(LinearLayout panel, ClientFilesGate.Reason gate) {
        int message;
        ErrorHints.Fix fix = ErrorHints.Fix.NONE;
        switch (gate) {
            case TERMUX_MISSING: message = R.string.err_termux_missing; fix = ErrorHints.Fix.SETUP; break;
            case TERMUX_DISABLED: message = R.string.err_termux_disabled; fix = ErrorHints.Fix.TERMUX_SETTINGS; break;
            case NO_RUNTIME: message = R.string.client_files_needs_setup; fix = ErrorHints.Fix.SETUP; break;
            case BUSY: message = R.string.client_files_wait; break;
            default: return;
        }
        // The same message with the same fix is already at the top of the screen: don't show it twice.
        if (errorText != null && errorText == errorFixText && errorFix == fix && errorText.equals(getString(message))) return;
        TextView reason = w.paragraph(getString(message), fix == ErrorHints.Fix.NONE ? pal.sub : pal.bad);
        reason.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        panel.addView(reason, w.params(Widgets.MATCH, Widgets.WRAP, 12, 0));
        if (fix != ErrorHints.Fix.NONE) {
            ErrorHints.Fix action = fix;
            panel.addView(w.small(getString(fixLabel(action)), () -> runFix(action)), w.params(Widgets.WRAP, Widgets.WRAP, 8, 0));
        }
    }

    private void chooseGameApks(String requestedPackage, boolean localPatch) {
        if (officialApkWorking || appUpdating || dependencyBusy || modBusy || clientCdnApplying != null || InstallResultReceiver.pending(this)) return;
        if (uninstallPromptActive) return;
        if (officialApkState().getInt("session", -1) >= 0) {
            resumePendingGameInstall();
            return;
        }
        String packageName = requestedPackage;
        apkFlow = LogFlow.restart(apkFlow, localPatch ? "apk-patch" : "apk-official", "package " + packageName);
        officialApkState().edit().remove("staged").apply();
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install_return, Toast.LENGTH_LONG).show();
            getSharedPreferences("setup", MODE_PRIVATE).edit()
                .putString("installAfterAllow", (localPatch ? "local-apk:" : "official-apk:") + requestedPackage).apply();
            apkFlow = LogFlow.end(apkFlow, "waiting for the install-apps permission: Settings opened");
            openSafely(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        String signer = OfficialApkInstaller.knownSigner(packageName);
        // No certificate to type when Google Play installed the game (Play only installs the publisher's build),
        // or when this phone already prepared that game with a certificate the user gave once.
        if (signer.isEmpty()) signer = OfficialApkInstaller.storeSigner(this, packageName);
        if (signer.isEmpty()) signer = officialSigners().getString(packageName, "");
        if (localPatch) {
            String installedSigner = OfficialApkInstaller.installedSigner(this, packageName);
            if (OfficialApkInstaller.matchesLocalSigner(installedSigner)) {
                List<Uri> own = installedOfficialApks(packageName, installedSigner);
                if (!own.isEmpty()) {
                    stageGameApks(packageName, installedSigner, true, own, false);
                    return;
                }
            }
        }
        if (!signer.isEmpty()) {
            // The official game is already on the phone: patch its own APK files, nothing to find or pick.
            List<Uri> own = localPatch ? installedOfficialApks(packageName, signer) : List.of();
            if (!own.isEmpty()) {
                record("Local APK from the installed game: " + own.size() + " file(s)");
                stageGameApks(packageName, signer, true, own, true);
                return;
            }
            openOfficialApkPicker(packageName, signer, localPatch);
            return;
        }
        if (localPatch) {
            // A game installed from outside Google Play (an APK site, another store) has no certificate the launcher
            // knows, and nobody can be expected to type one. Patching it in place adds nothing the phone does not
            // already run, so its own certificate is the reference; it is not remembered for official APKs.
            String own = OfficialApkInstaller.installedSigner(this, packageName);
            List<Uri> files = own.isEmpty() ? List.of() : installedOfficialApks(packageName, own);
            if (!files.isEmpty()) {
                record("Local APK from the installed game (not from Google Play): " + files.size() + " file(s)");
                stageGameApks(packageName, own, true, files, false);
                return;
            }
        }
        LogFlow.step(apkFlow, "no known certificate: asking for its fingerprint");
        EditText fingerprint = accountField(getString(R.string.official_apk_fingerprint));
        showDialog(getString(R.string.official_apk_verify_title), fingerprint, getString(R.string.official_apk_select), () -> {
            String value = fingerprint.getText().toString().trim().replace(":", "");
            if (!value.matches("[a-fA-F0-9]{64}")) {
                fingerprint.setError(getString(R.string.official_apk_fingerprint_invalid));
                return false;
            }
            openOfficialApkPicker(packageName, value, localPatch);
            return true;
        }, true, pal.ink);
    }

    private void openOfficialApkPicker(String packageName, String signer, boolean localPatch) {
        officialApkState().edit().putString("package", packageName).putString("signer", signer)
            .putBoolean("localPatch", localPatch).commit();
        Intent picker = new Intent(Intent.ACTION_OPEN_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("*/*")
            .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
        try {
            startActivityForResult(picker, OFFICIAL_APK_REQUEST);
            LogFlow.step(apkFlow, "file picker opened");
        } catch (android.content.ActivityNotFoundException error) {
            apkFlow = LogFlow.end(apkFlow, "no file picker on this phone");
            officialApkState().edit().clear().apply();
            Toast.makeText(this, R.string.official_apk_prepare_failed, Toast.LENGTH_LONG).show();
        }
    }

    private void prepareOfficialApks(Intent result) {
        SharedPreferences preferences = officialApkState();
        String packageName = preferences.getString("package", "");
        String signer = preferences.getString("signer", "");
        boolean localPatch = preferences.getBoolean("localPatch", false);
        preferences.edit().clear().apply();
        if (result == null || packageName.isEmpty() || signer.isEmpty()) {
            apkFlow = LogFlow.end(apkFlow, result == null ? "no file picked" : "picked, but the package or certificate was forgotten");
            return;
        }
        List<Uri> files = new ArrayList<>();
        android.content.ClipData clip = result.getClipData();
        if (clip != null && clip.getItemCount() <= 64) {
            for (int i = 0; i < clip.getItemCount(); i++) {
                Uri uri = clip.getItemAt(i).getUri();
                if (uri != null && !files.contains(uri)) files.add(uri);
            }
        } else if (clip == null && result.getData() != null) {
            files.add(result.getData());
        }
        if (files.isEmpty()) {
            apkFlow = LogFlow.end(apkFlow, "the picker returned no usable file");
            return;
        }
        stageGameApks(packageName, signer, localPatch, files, true);
    }

    /** The installed game's base and split APK files, when that copy is signed with {@code signer}; else empty. */
    private List<Uri> installedOfficialApks(String packageName, String signer) {
        android.content.pm.PackageInfo current = OfficialApkInstaller.installed(this, packageName);
        try {
            if (current == null || current.applicationInfo == null || !OfficialApkInstaller.hasSigner(current, signer)) {
                return List.of();
            }
        } catch (IOException unreadable) {
            return List.of();
        }
        List<Uri> files = new ArrayList<>();
        android.content.pm.ApplicationInfo app = current.applicationInfo;
        if (app.sourceDir == null || !new java.io.File(app.sourceDir).canRead()) return List.of();
        files.add(Uri.fromFile(new java.io.File(app.sourceDir)));
        if (app.splitSourceDirs != null) {
            for (String split : app.splitSourceDirs) {
                if (split == null || !new java.io.File(split).canRead()) return List.of();
                files.add(Uri.fromFile(new java.io.File(split)));
            }
        }
        return files;
    }

    private void stageGameApks(String packageName, String signer, boolean localPatch, List<Uri> files, boolean remember) {
        officialApkWorking = true;
        localApkWorking = localPatch;
        LogFlow.step(apkFlow, "staging " + files.size() + " file(s), local patch " + localPatch);
        render();
        executeIfActive(updateExecutor, () -> {
            OfficialApkInstaller.Plan plan;
            try {
                plan = OfficialApkInstaller.stage(getApplicationContext(), packageName, files, signer, localPatch);
            } catch (IOException | RuntimeException error) {
                String detail = ErrorHints.describe(error);
                apkFlow = LogFlow.end(apkFlow, "preparation failed: " + LogDetail.brief(error));
                postIfActive(() -> {
                    officialApkWorking = false;
                    localApkWorking = false;
                    record((localPatch ? "Local APK preparation failed: " : "Official APK preparation failed: ") + detail);
                    int reason = ErrorHints.officialApk(detail);
                    if (reason == R.string.official_apk_prepare_failed && localPatch) reason = R.string.local_apk_prepare_failed;
                    // A dialog, not a toast: the reason is two sentences. The exception is in the log above, for support.
                    showDialog(getString(R.string.official_apk_failed_title), getString(reason),
                        getString(R.string.ok), null, false);
                    render();
                });
                return;
            }
            if (remember) officialSigners().edit().putString(packageName, signer).apply();
            LogFlow.step(apkFlow, "staged as session " + plan.sessionId() + ", needs uninstall " + plan.needsUninstall());
            offerOfficialInstall(plan);
        });
    }

    /** The official certificate per game package, kept once an APK set signed with it was prepared. */
    private SharedPreferences officialSigners() {
        return getSharedPreferences("official-apk-signers", MODE_PRIVATE);
    }

    private synchronized void offerOfficialInstall(OfficialApkInstaller.Plan plan) {
        if (destroyed) {
            apkFlow = LogFlow.end(apkFlow, "staged session " + plan.sessionId() + " abandoned: the screen was closed");
            abandonPreparedGameInstall(plan.sessionId());
            return;
        }
        officialPreparedSession = plan.sessionId();
        officialApkState().edit().putInt("staged", plan.sessionId()).apply();
        ui.post(() -> {
            if (!destroyed) confirmOfficialInstall(plan);
        });
    }

    private void confirmOfficialInstall(OfficialApkInstaller.Plan plan) {
        boolean[] accepted = {false};
        localApkWorking = false;
        int body = plan.localPatch()
            ? (plan.needsUninstall() ? R.string.local_apk_remove_warning : R.string.local_apk_install_confirmation)
            : (plan.needsUninstall() ? R.string.official_apk_remove_warning : R.string.official_apk_install_confirmation);
        TextView message = w.paragraph(getString(body, plan.packageName()), pal.sub);
        message.setPadding(0, w.dp(12), 0, w.dp(8));
        Dialog dialog = showDialog(getString(plan.localPatch() ? R.string.local_apk_patch : R.string.official_apk_restore), message,
            getString(plan.needsUninstall() ? R.string.official_apk_remove : R.string.official_apk_install), () -> {
                accepted[0] = startOfficialInstall(plan);
                return true;
            }, true, plan.needsUninstall() ? pal.bad : pal.ink, false);
        dialog.setOnDismissListener(ignored -> {
            if (!accepted[0]) {
                apkFlow = LogFlow.end(apkFlow, "not installed: the confirmation was dismissed or the install could not start");
                abandonPreparedGameInstall(plan.sessionId());
                officialPreparedSession = -1;
                officialApkState().edit().remove("staged").apply();
                officialApkWorking = false;
                if (!destroyed) render();
            }
        });
    }

    private boolean startOfficialInstall(OfficialApkInstaller.Plan plan) {
        if (modBusy || clientCdnApplying != null) {
            LogFlow.step(apkFlow, "install refused: a MOD or game file job is running");
            return false;
        }
        if (!getPackageManager().canRequestPackageInstalls()) {
            LogFlow.step(apkFlow, "install refused: the install-apps permission is off");
            Toast.makeText(this, R.string.allow_install, Toast.LENGTH_LONG).show();
            return false;
        }
        if (!plan.matches(OfficialApkInstaller.installed(this, plan.packageName()))) {
            LogFlow.step(apkFlow, "install refused: the installed game changed since staging");
            Toast.makeText(this, R.string.official_apk_package_changed, Toast.LENGTH_LONG).show();
            return false;
        }
        try {
            if (!officialApkState().edit().putInt("session", plan.sessionId())
                    .putString("package", plan.packageName()).putBoolean("ready", !plan.needsUninstall()).commit()) {
                throw new IOException("Cannot save install state");
            }
            if (plan.needsUninstall()) {
                Intent uninstall = new Intent(Intent.ACTION_UNINSTALL_PACKAGE, Uri.parse("package:" + plan.packageName()));
                uninstall.putExtra(Intent.EXTRA_RETURN_RESULT, true);
                uninstallPromptActive = true;
                try {
                    startActivityForResult(uninstall, OFFICIAL_UNINSTALL_REQUEST);
                    LogFlow.step(apkFlow, "asked Android to uninstall the current game first");
                } catch (RuntimeException error) {
                    uninstallPromptActive = false;
                    officialApkState().edit().remove("session").remove("package").remove("ready").apply();
                    throw error;
                }
            }
            officialPreparedSession = -1;
            officialApkState().edit().remove("staged").apply();
            officialApkWorking = false;
            ui.removeCallbacks(apkInstallPoll);
            ui.postDelayed(apkInstallPoll, 1500);
            if (!plan.needsUninstall()) resumePendingGameInstall();
            render();
            return true;
        } catch (IOException | RuntimeException error) {
            if (officialApkState().getInt("session", -1) == plan.sessionId()) {
                officialApkState().edit().remove("session").remove("package").remove("ready").apply();
            }
            LogFlow.step(apkFlow, "install could not start: " + LogDetail.brief(error));
            Toast.makeText(this, R.string.official_apk_prepare_failed, Toast.LENGTH_LONG).show();
            return false;
        }
    }

    private void completeOfficialUninstall(int resultCode) {
        uninstallPromptActive = false;
        LogFlow.step(apkFlow, "uninstall prompt answered: " + (resultCode == RESULT_OK ? "OK" : resultCode == RESULT_CANCELED ? "CANCELED" : String.valueOf(resultCode)));
        resumePendingGameInstall();
    }

    private void resumePendingGameInstall() {
        if (!visible) return;
        SharedPreferences state = officialApkState();
        int session = state.getInt("session", -1);
        String packageName = state.getString("package", "");
        if (session < 0 || packageName.isEmpty()) return;
        Context app = getApplicationContext();
        GAME_INSTALL_WORK.start(() -> {
            if (!visible || state.getInt("session", -1) != session) return;
            // If the uninstall dialog was in front when the query started, do not cancel on that old answer
            // just because the launcher gained focus while Binder was busy. The next poll asks again.
            boolean promptWasActive = uninstallPromptActive;
            boolean wasFocused = windowFocused;
            PackageInstaller.SessionInfo info;
            boolean installed;
            try {
                info = app.getPackageManager().getPackageInstaller().getSessionInfo(session);
                installed = OfficialApkInstaller.installed(app, packageName) != null;
            } catch (RuntimeException error) {
                LogDetail.changed("install", "game-session-query", session + ":" + LogDetail.brief(error),
                    "game session " + session + " check failed: " + LogDetail.brief(error));
                return; // Unknown is not a missing session; retry on the next poll.
            }
            if (!visible || state.getInt("session", -1) != session) return;
            boolean ready = state.getBoolean("ready", false);
            ApkInstallState.Action action = ApkInstallState.resume(installed, info != null,
                info != null && info.isSealed(), promptWasActive || uninstallPromptActive,
                wasFocused && windowFocused, ready);
            if (action == ApkInstallState.Action.WAIT) return;
            try {
                if (action == ApkInstallState.Action.INSTALL) {
                    OfficialApkInstaller.commit(app, session, packageName);
                    apkFlow = LogFlow.end(apkFlow, "session " + session + " handed to the installer");
                } else if (action == ApkInstallState.Action.CANCEL) {
                    if (!OfficialApkInstaller.abandon(app, session)) return;
                    if (info == null && (ready || !installed)) {
                        InstallResultReceiver.recordPreparedFailure(app, packageName, "prepared install session is gone");
                    }
                    apkFlow = LogFlow.end(apkFlow, "session " + session + " abandoned (" + action + ")");
                } else {
                    apkFlow = LogFlow.end(apkFlow, "session " + session + " already handed to the installer");
                }
            } catch (IOException | RuntimeException error) {
                apkFlow = LogFlow.end(apkFlow, "session " + session + " could not be completed: " + LogDetail.brief(error));
                if (!OfficialApkInstaller.abandon(app, session)) return; // Keep the journal for recovery.
                InstallResultReceiver.recordPreparedFailure(app, packageName, LogDetail.brief(error));
            }
            // The journal remains set during the Binder call, including across Activity recreation.
            // Do not clear a newer install's state when a delayed result comes back.
            if (state.getInt("session", -1) != session) return;
            state.edit().remove("session").remove("package").remove("ready").apply();
            postIfActive(() -> {
                if (visible) render();
            });
        });
    }

    private void abandonPreparedGameInstall(int session) {
        Context app = getApplicationContext();
        InstallSessionWork.THREAD.execute(() -> OfficialApkInstaller.abandon(app, session));
    }

    private void openClientDistribution(RegionProfile region) {
        if (distributionLoading) return;
        distributionLoading = true;
        render();
        String cached = clientCdnPrefs().getString(region.name + ".source", null);
        executeIfActive(updateExecutor, () -> {
            java.net.URI source = ClientCdn.fetchDownloadPage(region.name, cached);
            postIfActive(() -> {
                distributionLoading = false;
                if (screen != Screen.CLIENT_CDN && screen != Screen.CLIENT_CHECK) return;
                render();
                if (!visible || !region.name.equals(selectedRegion().name)) return;
                try {
                    startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(source.toString())));
                } catch (android.content.ActivityNotFoundException error) {
                    logThrowable("client", "No app opens the download page", error);
                    setClientAuditNotice(region.name, getString(R.string.client_cdn_open_failed), true);
                }
            });
        });
    }

    private void scheduleClientCdnProgress() {
        if (visible && clientCdnJob != null && clientCdnApplying != null && !ui.hasCallbacks(clientCdnProgressPoll)) {
            ui.postDelayed(clientCdnProgressPoll, 2200);
        }
    }

    private void pollClientCdnProgress() {
        // Not in the background: each look is a Termux command, and its answer would only wait for the screen (onStart
        // starts the looks again).
        if (destroyed || !visible || clientCdnJob == null || clientCdnApplying == null
                || (screen != Screen.CLIENT_CHECK && screen != Screen.CLIENT_CDN)) return;
        long now = SystemClock.elapsedRealtime();
        if (clientCdnProgressRequested > 0 && now - clientCdnProgressRequested < 6000) {
            scheduleClientCdnProgress();
            return;
        }
        askClientCdnProgress(now);
        scheduleClientCdnProgress();
    }

    private void askClientCdnProgress(long now) {
        Intent callback = new Intent(CLIENT_CDN_PROGRESS_RESULT).putExtra("cdnJob", clientCdnJob);
        if (ClientCdnCommand.progress(this, clientCdnJob, callback)) {
            clientCdnProgressRequested = now;
            logDispatch(CLIENT_CDN_PROGRESS_RESULT, new String[] {"clientcdn-progress", clientCdnJob}, true, null);
        } else {
            logDispatch(CLIENT_CDN_PROGRESS_RESULT, new String[] {"clientcdn-progress", clientCdnJob}, false, termuxRefusal());
            TermuxResultReceiver.clear(this, CLIENT_CDN_PROGRESS_RESULT);
        }
    }

    private void handleClientCdnProgress(Intent intent) {
        if (clientCdnJob == null || !clientCdnJob.equals(intent.getStringExtra("cdnJob"))) {
            ignoredResult(CLIENT_CDN_PROGRESS_RESULT, clientCdnJob == null ? "no client files job runs" : "answer for another job");
            return;
        }
        clientCdnProgressRequested = 0;
        Bundle result = intent.getBundleExtra("result");
        if (result == null || result.getInt("exitCode", -1) != 0) return;
        java.util.regex.Matcher report = java.util.regex.Pattern.compile(
            "(?m)^CRADLE_PROGRESS (connect|scan|download|write) ([0-9]{1,9}) ([0-9]{1,9})"
            + "(?: ([0-9]{1,15}) ([0-9]{1,15}) ([0-9]{1,15})(?: ([0-9]{1,10}))?)?$"
        ).matcher(termuxOutput(result));
        if (!report.find()) return;
        int label = switch (report.group(1)) {
            case "scan" -> R.string.client_manage_progress_scan;
            case "download" -> R.string.client_manage_progress_download;
            case "write" -> R.string.client_manage_progress_write;
            default -> R.string.client_manage_progress_connect;
        };
        int total = Integer.parseInt(report.group(3));
        long bytes = report.group(5) == null ? 0 : Long.parseLong(report.group(5));
        long received = bytes == 0 ? 0 : Math.min(bytes, Long.parseLong(report.group(4)));
        long rate = report.group(6) == null ? 0 : Long.parseLong(report.group(6));
        long eta = report.group(7) == null ? 0 : Long.parseLong(report.group(7));
        ClientProgress progress = new ClientProgress(label, Math.min(Integer.parseInt(report.group(2)), total),
            total, received, bytes, rate, eta);
        long now = SystemClock.elapsedRealtime();
        if (progress.equals(clientCdnProgress)) {
            if (rate == 0 || clientCdnRateStale || now - clientCdnProgressUpdated < 12000) return;
            clientCdnRateStale = true;
        } else {
            clientCdnProgress = progress;
            clientCdnProgressUpdated = now;
            clientCdnRateStale = false;
            // Progress that moves proves the job alive: its deadline counts from here.
            clientFilesLastCheck = false;
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit()
                .putLong(BUSY_CLIENT_FILES, now + BusyDeadline.CLIENT_FILES_MS).apply();
            if (!report.group(1).equals(cdnPhaseSeen)) {
                LauncherLog.event("client", "Client files " + clientCdnOperation + " now " + report.group(1) + " "
                    + progress.done() + "/" + total + (bytes > 0 ? ", " + received + "/" + bytes + " bytes" : ""));
                cdnPhaseSeen = report.group(1);
            }
        }
        if (screen == Screen.CLIENT_CHECK || screen == Screen.CLIENT_CDN) render();
    }

    private void setClientAuditNotice(String region, String message, boolean error) {
        setClientNotice(region, message, error, true);
    }

    private void setClientCdnNotice(String region, String message, boolean error) {
        setClientNotice(region, message, error, false);
    }

    private void setClientNotice(String region, String message, boolean error, boolean audit) {
        setClientNotice(region, message, error, audit, ErrorHints.Fix.NONE);
    }

    /** {@code fix} is the one button shown under an error notice, or NONE. */
    private void setClientNotice(String region, String message, boolean error, boolean audit, ErrorHints.Fix fix) {
        if (message != null) {
            LauncherLog.event("client", (audit ? "check" : "update") + " notice for " + region + (error ? " (error)" : "")
                + (fix == ErrorHints.Fix.NONE ? "" : " fix " + fix) + ": " + clip(message, 200));
        }
        ClientNotice notice = message == null ? null : new ClientNotice(region, message, error, fix);
        if (audit) clientAuditNotice = notice;
        else clientCdnNotice = notice;
        if (screen == Screen.CLIENT_CDN || screen == Screen.CLIENT_CHECK) render();
    }

    private void fetchClientCdn(RegionProfile region) {
        ClientFilesGate.Reason gate = clientFilesGate();
        if (gate != ClientFilesGate.Reason.READY) {
            LauncherLog.event("client", "Update check for " + region.name + " not started: " + gate + busyFlags());
            render();
            return;
        }
        String gamePackage = clientPackage(region);
        android.content.pm.PackageInfo installed;
        try {
            installed = getPackageManager().getPackageInfo(gamePackage, 0);
        } catch (PackageManager.NameNotFoundException missing) {
            LauncherLog.event("client", "Update check: " + gamePackage + " is not installed");
            setClientCdnNotice(region.name, getString(R.string.client_cdn_install_first), true);
            return;
        }
        clientCdnWorking = region.name;
        clientCdnFreshRegion = null;
        setClientCdnNotice(region.name, null, false);
        executeIfActive(updateExecutor, () -> {
            try {
                java.util.ArrayList<String> apkPaths = new java.util.ArrayList<>();
                if (installed.applicationInfo != null) {
                    apkPaths.add(installed.applicationInfo.sourceDir);
                    if (installed.applicationInfo.splitSourceDirs != null)
                        java.util.Collections.addAll(apkPaths, installed.applicationInfo.splitSourceDirs);
                }
                ClientCdn.Result result = ClientCdn.fetchMetadata(region.name, installed.versionName, gamePackage,
                    apkPaths.toArray(new String[0]));
                String prefix = region.name + ".";
                clientCdnPrefs().edit()
                    .putString(prefix + "live", result.liveBuild)
                    .putString(prefix + "applicationVersion", result.applicationVersion)
                    .putString(prefix + "configKey", result.configKey)
                    .putString(prefix + "matrixHash", result.matrixHash)
                    .putString(prefix + "preload", result.preloadBuild)
                    .putString(prefix + "launch", result.launchBuild)
                    .putString(prefix + "source", result.androidSource.toString())
                    .apply();
                postIfActive(() -> {
                    clientCdnWorking = null;
                    clientCdnFreshRegion = region.name;
                    android.content.pm.PackageInfo current = OfficialApkInstaller.installed(this, gamePackage);
                    if (current == null || current.lastUpdateTime != installed.lastUpdateTime ||
                            !gamePackage.equals(clientPackage(region)) || !region.name.equals(selectedRegion().name)) {
                        setClientCdnNotice(region.name, getString(R.string.official_apk_package_changed), true);
                        return;
                    }
                    if (result.preloadBuild == null) {
                        setClientCdnNotice(region.name, getString(R.string.client_cdn_unavailable), true);
                        return;
                    }
                    runClientCdn(region, null);
                });
            } catch (java.io.IOException | RuntimeException error) {
                // A RuntimeException (HttpURLConnection can throw one; ClientCdn.read passes it on) would otherwise end the
                // launcher with this check's flag still set.
                logThrowable("client", "Client update metadata for " + region.name + " could not be fetched", error);
                postIfActive(() -> {
                    clientCdnWorking = null;
                    setClientCdnNotice(region.name, getString(R.string.client_cdn_failed, region.name), true);
                });
            }
        });
    }

    private void runClientCdn(RegionProfile region, String operation) {
        if ("repair".equals(operation) && (!region.name.equals(clientAuditRegion) || clientAuditPlan == null)) return;
        ClientFilesGate.Reason gate = clientFilesGate();
        if (gate != ClientFilesGate.Reason.READY) {
            // The buttons are disabled with this reason under them; a tap that raced the state change only re-renders.
            LauncherLog.event("client", "Client files " + (operation == null ? "update" : operation) + " for " + region.name
                + " not started: " + gate + busyFlags());
            render();
            return;
        }
        String gamePackage = clientPackage(region);
        if (!installed(gamePackage)) {
            setClientNotice(region.name, getString(R.string.client_cdn_install_first), true, operation != null);
            return;
        }
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            pendingCdnApply = region.name;
            pendingCdnOperation = operation;
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, CLIENT_CDN_PERMISSION_REQUEST);
            return;
        }
        SharedPreferences prefs = clientCdnPrefs();
        String prefix = region.name + ".";
        String version = operation == null ? prefs.getString(prefix + "applicationVersion", "") : "";
        String build = prefs.getString(prefix + "preload", "");
        String sha = prefs.getString(prefix + "matrixHash", "");
        if (operation != null && version.isEmpty()) {
            try {
                String name = getPackageManager().getPackageInfo(gamePackage, 0).versionName;
                if (name != null && name.matches("[0-9]{1,3}(?:[.][0-9]{1,3}){2}(?:[.][0-9]+)?")) {
                    version = name.replaceFirst("^([0-9]+[.][0-9]+[.][0-9]+).*", "$1");
                }
            } catch (PackageManager.NameNotFoundException ignored) {
                LauncherLog.event("client", "Files check: " + gamePackage + " vanished before its version was read");
            }
        }
        if (version.isEmpty() || (operation == null && (build.isEmpty() || sha.isEmpty()))) {
            setClientNotice(region.name, getString(R.string.client_cdn_unavailable), true, operation != null);
            return;
        }
        // The update's size is worked out in Termux; a repair's size is what the check found missing.
        if (operation == null || "repair".equals(operation)) {
            String meteredJob = "game files " + (operation == null ? "update to " + build : "repair") + " for " + region.name;
            if (askBeforeMeteredDownload(meteredJob, operation == null ? -1 : clientAuditBytes, () -> runClientCdn(region, operation))) return;
            meteredDownload.finished(meteredJob);
        }

        String regionKey = region.name.toLowerCase(java.util.Locale.ROOT);
        String[] args;
        if (operation == null) {
            args = new String[] {"apply", gamePackage, regionKey, version, build, sha};
        } else if ("repair".equals(operation)) {
            args = new String[] {"repair", gamePackage, regionKey, version, clientAuditPlan};
        } else {
            clientAuditPlan = null;
            clientAuditRegion = null;
            args = new String[] {"quick".equals(operation) ? "quick" : "audit", gamePackage, regionKey, version};
        }
        String cachedKey = prefs.getString(prefix + "configKey", "");
        if (cachedKey.matches("[A-Za-z0-9_-]{16}")) {
            String[] withKey = java.util.Arrays.copyOf(args, args.length + 1);
            withKey[args.length] = "--config-key=" + cachedKey;
            args = withKey;
        }
        String job = java.util.UUID.randomUUID().toString().replace("-", "");
        Intent result = new Intent(CLIENT_CDN_APPLY_RESULT).putExtra("cdnRegion", region.name)
            .putExtra("cdnOperation", operation).putExtra("cdnBuild", build).putExtra("cdnPackage", gamePackage);
        try {
            if (!ClientCdnCommand.run(this, job, args, result)) throw new IllegalStateException("ClientCdnCommand.run returned false: " + termuxRefusal());
            logDispatch(CLIENT_CDN_APPLY_RESULT, args, true, null);
            clientCdnApplying = region.name;
            clientCdnOperation = operation;
            clientCdnJob = job;
            clientFilesLastCheck = false;
            // Kept with its deadline, so a launcher swiped away meanwhile still shows this job (restoreBusyOperations).
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit()
                .putString(BUSY_CLIENT_FILES + ClientFilesJob.JOB, job)
                .putString(BUSY_CLIENT_FILES + ClientFilesJob.REGION, region.name)
                .putString(BUSY_CLIENT_FILES + ClientFilesJob.OPERATION, ClientFilesJob.stored(operation)).apply();
            armBusyDeadline(BUSY_CLIENT_FILES, BusyDeadline.CLIENT_FILES_MS);
            clientCdnProgressRequested = 0;
            clientCdnProgress = null;
            cdnPhaseSeen = null;
            setClientNotice(region.name, null, false, operation != null);
            scheduleClientCdnProgress();
        } catch (IOException | IllegalStateException | SecurityException error) {
            logThrowable("termux", "Client files command not sent (" + describeCommand(args) + ")", error);
            TermuxResultReceiver.clear(this, CLIENT_CDN_APPLY_RESULT);
            // Nothing reached Termux: say which of its problems it is, with the button that fixes it.
            String code = termuxSendFailureCode();
            setClientNotice(region.name, getString(ErrorHints.messageFor(code, null)), true, operation != null,
                ErrorHints.fixFor(code, null));
        }
    }


    private void handleClientAuditResult(String region, Bundle result) {
        String output = result == null ? "" : termuxOutput(result);
        if (output.contains("CRADLE_AUDIT_SHIZUKU_UNAVAILABLE")) {
            setClientNotice(region, getString(R.string.client_audit_shizuku_unavailable), true, true, ErrorHints.Fix.OPEN_SHIZUKU);
            return;
        }
        if (result != null && result.getInt("exitCode", -1) == 0
            && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK) {
            java.util.regex.Matcher quick = java.util.regex.Pattern.compile(
                "(?m)^CRADLE_AUDIT_FAST ([0-9]{1,9}) ([0-9]{1,16}) ([0-9a-f]{64})$"
            ).matcher(output);
            if (quick.find()) {
                int missing = Integer.parseInt(quick.group(1));
                clientAuditRegion = region;
                clientAuditPlan = missing > 0 ? quick.group(3) : null;
                clientAuditBytes = Long.parseLong(quick.group(2));
                clientAuditMissing = missing;
                // The status line says what was found and when; no separate message repeats it.
                keepClientCheck(region, missing == 0 ? ClientFilesView.LastCheck.Result.COMPLETE
                    : ClientFilesView.LastCheck.Result.MISSING, missing);
                setClientAuditNotice(region, null, false);
                return;
            }
            java.util.regex.Matcher audit = java.util.regex.Pattern.compile(
                "(?m)^CRADLE_AUDIT ([0-9]{1,9}) ([0-9]{1,9}) ([0-9]{1,9}) ([0-9]{1,16}) ([0-9a-f]{64})$"
            ).matcher(output);
            if (audit.find()) {
                int missing = Integer.parseInt(audit.group(1));
                clientAuditRegion = region;
                clientAuditPlan = missing > 0 ? audit.group(5) : null;
                clientAuditBytes = Long.parseLong(audit.group(4));
                clientAuditMissing = missing;
                keepClientCheck(region, missing == 0 ? ClientFilesView.LastCheck.Result.COMPLETE
                    : ClientFilesView.LastCheck.Result.MISSING, missing);
                setClientAuditNotice(region, getString(R.string.client_audit_compared,
                    Integer.parseInt(audit.group(2)), Integer.parseInt(audit.group(3))), false);
                return;
            }
            java.util.regex.Matcher repaired = java.util.regex.Pattern.compile(
                "(?m)^CRADLE_REPAIRED ([0-9]{1,9})$").matcher(output);
            if (repaired.find()) {
                clientAuditPlan = null;
                clientAuditRegion = region;
                int restored = Integer.parseInt(repaired.group(1));
                // Shown as the status ("Restored N files", check again to confirm); nothing restored leaves it unknown.
                keepClientCheck(region, restored > 0 ? ClientFilesView.LastCheck.Result.REPAIRED : null, restored);
                setClientAuditNotice(region, null, false);
                return;
            }
            if (output.contains("CRADLE_AUDIT_GAME_RUNNING")) {
                setClientAuditNotice(region, getString(R.string.client_audit_game_running), true);
                return;
            }
            clientAuditPlan = null;
            if (output.contains("CRADLE_AUDIT_INDEX_DIFFERENT")) {
                setClientAuditNotice(region, getString(R.string.client_audit_index_different), true);
                return;
            }
            if (output.contains("CRADLE_AUDIT_PLAN_DIFFERENT")) {
                setClientAuditNotice(region, getString(R.string.client_audit_plan_different), true);
                return;
            }
        }
        clientAuditPlan = null;
        setClientNotice(region, getString(R.string.client_audit_failed), true, true, ErrorHints.Fix.EXPORT_LOGS);
    }

    private void chooseRegion(int position) {
        if (position == selectedRegionIndex) return;
        if (modBusy) {
            // The MOD screen and its answer belong to the game of the region it started for: switch once it has answered.
            LauncherLog.event("region", "Region change to " + REGIONS[position].name + " refused: a MOD "
                + (modRestoring ? "restore" : "apply") + " is still running");
            Toast.makeText(this, R.string.mod_wait_region, Toast.LENGTH_LONG).show();
            render();
            return;
        }
        if (askBeforeClosingGame(GameGuard.Action.REGION, () -> chooseRegion(position))) return;
        stopRelayVpn();
        selectedRegionIndex = position;
        getPreferences(MODE_PRIVATE).edit().putString("regionPackage", REGIONS[position].packageName).apply();
        refreshWizard();
        if (typingAddress()) render();
    }

    private void renderRegion() {
        addSubScreenBar(getString(R.string.settings_game_connection));
        SharedPreferences prefs = getSharedPreferences("public-server", MODE_PRIVATE);
        boolean enabled = prefs.getBoolean("enabled", false);
        String proxy = outboundProxy();
        String origin = customAddress();
        ConnectionView view = ConnectionView.of(enabled, origin != null, proxy != null);
        LogDetail.changed("connection", "connection-view", view.status.name(), "Game connection screen: " + view.status);

        // One card: the game PLAY opens and where its login goes; the choices below change it.
        UiKit.Band card = w.card();
        RegionProfile shown = selectedRegion();
        card.addView(gameHeader(shown, gameInfo(clientPackage(shown))));
        String where;
        switch (view.status) {
            case CUSTOM: where = getString(R.string.connection_custom, origin); break;
            case CUSTOM_ADDRESS: where = getString(R.string.connection_custom_needs_address); break;
            case PROXY_INVALID: where = getString(R.string.connection_proxy_invalid); break;
            default: where = getString(R.string.connection_local); break;
        }
        w.addStatusLine(card, toneColor(view.tone), where, toneTitle(view.tone), 18);
        if (proxy != null && !proxy.isEmpty()) {
            LinearLayout lines = w.statusDetails();
            card.addView(lines);
            w.statusDetail(lines, getString(R.string.outbound_proxy) + " · " + proxy, pal.sub);
        }
        content.addView(card, w.cardParams());

        content.addView(w.section(getString(R.string.region)));
        content.addView(w.divider());
        // Each region says whether its game is on the phone, so picking one without it is not a surprise.
        List<String> clients = installedClients();
        for (int index = 0; index < REGIONS.length; index++) {
            int position = index;
            boolean gameInstalled = ClientPackages.installedFor(REGIONS[index].name, clients);
            content.addView(w.radioRow(REGIONS[index].name,
                getString(gameInstalled ? R.string.region_installed : R.string.region_not_installed),
                index == selectedRegionIndex, () -> chooseRegion(position)));
            content.addView(w.divider());
        }
        content.addView(w.section(getString(R.string.connection_section_server)));
        content.addView(w.divider());
        LinearLayout body = padded(14);
        EditText address = accountField(getString(R.string.public_address_hint));
        address.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        address.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_DONE);
        address.setText(typedAddress());
        address.setId(View.generateViewId());
        TextView hint = w.paragraph(getString(R.string.public_address_invalid), pal.bad);
        hint.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        address.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence text, int start, int count, int after) { }
            @Override public void onTextChanged(CharSequence text, int start, int before, int count) { }
            @Override public void afterTextChanged(android.text.Editable text) {
                // Nothing is saved or stopped per keystroke: the address is committed when typing ends.
                addressDraft = text.toString();
                hint.setVisibility(addressHintShown() ? View.VISIBLE : View.GONE);
            }
        });
        address.setOnEditorActionListener((field, action, event) -> {
            if (field == addressField) commitAddress();
            return false;
        });
        address.setOnFocusChangeListener((field, focused) -> {
            if (!focused && field == addressField) commitAddress();
        });
        addressField = address;
        content.addView(w.toggleRow(getString(R.string.custom_server), getString(R.string.custom_server_note), enabled, this::setCustomServer));
        content.addView(w.divider());
        // The field's own label: its hint disappears once something is typed, and TalkBack reads the label with it.
        TextView label = w.caption(getString(R.string.public_address_label));
        label.setLabelFor(address.getId());
        body.addView(label, w.params(Widgets.MATCH, Widgets.WRAP, 0, 6));
        body.addView(address);
        hint.setVisibility(addressHintShown() ? View.VISIBLE : View.GONE);
        body.addView(hint, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));
        // Only address problems show here (an invalid address reported by PLAY is the hint above); any other error is
        // at the top of the screen with its fix button.
        content.addView(body);
        content.addView(w.divider());
        content.addView(w.section(getString(R.string.connection_section_network)));
        content.addView(w.divider());
        String status = proxy == null ? getString(R.string.outbound_proxy_invalid)
            : proxy.isEmpty() ? getString(R.string.outbound_direct) : proxy;
        content.addView(w.row(getString(R.string.outbound_proxy), status,
            proxy == null ? pal.bad : pal.sub, w.chevronBox(), this::showOutboundProxyDialog));
        content.addView(w.divider());
        content.addView(w.space(24));
    }

    private SharedPreferences onlinePrefs() {
        return getSharedPreferences("online-play", MODE_PRIVATE);
    }

    /** The Online switch. Off unless the user turned it on. */
    private boolean onlineWanted() {
        return onlinePrefs().getBoolean("enabled", false);
    }

    /** Whether the server was last started with online play on. */
    private boolean onlineApplied() {
        return onlinePrefs().getBoolean("applied", false);
    }

    private void renderOnline() {
        addSubScreenBar(getString(R.string.set_online));
        boolean serverUp = runtimeState.mode == RuntimeState.Mode.LOCAL;
        OnlinePlay view = OnlinePlay.of(onlineWanted(), onlineApplied(), customServer(), serverUp, onlineSnapshot, onlineAsked);
        LogDetail.changed("online", "online-view", view.status.name(), "Online play screen: " + view.status);

        UiKit.Band card = w.card();
        int title;
        int detail = 0;
        switch (view.status) {
            case CUSTOM_SERVER: title = R.string.online_custom; break;
            case NEXT_PLAY: title = R.string.online_next_play; break;
            case CONNECTING: title = R.string.online_connecting; break;
            case ONLINE: title = R.string.online_on; break;
            case MISSING: title = R.string.online_missing; detail = R.string.online_missing_note; break;
            case ENDING: title = R.string.online_ending; break;
            default: title = R.string.online_off; break;
        }
        w.addStatusLine(card, toneColor(view.tone), getString(title), toneTitle(view.tone), 0);
        LinearLayout lines = w.statusDetails();
        if (detail != 0) w.statusDetail(lines, getString(detail), pal.sub);
        if (view.status == OnlinePlay.Status.ONLINE) w.statusDetail(lines, getString(R.string.online_players, onlineSnapshot.players), pal.sub);
        card.addView(lines);
        content.addView(card, w.cardParams());

        content.addView(w.divider());
        content.addView(w.toggleRow(getString(R.string.online_switch), null, onlineWanted(), this::setOnline));
        content.addView(w.divider());

        content.addView(w.section(getString(R.string.online_friends)));
        content.addView(w.divider());
        // Both need the running program: the code is its identity, and it is the one that looks for the friend.
        boolean ready = onlineWanted() && onlineSnapshot != null;
        View share = w.row(getString(R.string.online_share), null, pal.sub,
            w.chevronBox(), ready ? this::shareFriendCode : null);
        content.addView(ready ? share : w.disabled(share));
        content.addView(w.divider());
        boolean canAdd = ready && !onlineAdding;
        View add = w.row(getString(R.string.online_add), onlineAdding ? getString(R.string.online_adding) : null, pal.sub,
            w.chevronBox(), canAdd ? this::showAddFriendDialog : null);
        content.addView(canAdd ? add : w.disabled(add));
        content.addView(w.divider());
        content.addView(w.space(24));

        if (!ui.hasCallbacks(onlinePoll)) ui.postDelayed(onlinePoll, onlineAsked ? 4_000 : 0);
    }

    /** While the screen shows, asks the program every few seconds; it is the only one that knows whether the phone is online. */
    private void pollOnline() {
        ui.removeCallbacks(onlinePoll);
        if (screen != Screen.ONLINE || !visible) {
            // The next visit starts from a fresh answer.
            onlineAsked = false;
            onlineSnapshot = null;
            return;
        }
        executeIfActive(onlineExecutor, () -> {
            OnlinePlay.Snapshot answer = OnlineLink.read(OnlineLink.PORT);
            postIfActive(() -> {
                String before = onlineSnapshot == null ? "" : onlineSnapshot.code + onlineSnapshot.describe();
                boolean changed = !onlineAsked || !before.equals(answer == null ? "" : answer.code + answer.describe());
                onlineAsked = true;
                onlineSnapshot = answer;
                if (answer != null && !onlineWanted()) endOnline();
                if (changed && screen == Screen.ONLINE) render();
                if (visible) ui.postDelayed(onlinePoll, 4_000);
            });
        });
    }

    private void setOnline(boolean checked) {
        onlinePrefs().edit().putBoolean("enabled", checked).apply();
        LauncherLog.event("online", "Online play switched " + (checked ? "on" : "off") + ", server started with it " + onlineApplied());
        // Off means off now, not at the next PLAY. The server goes on without it.
        if (!checked && onlineApplied()) endOnline();
        render();
    }

    /** Ends online play in the running server, asked again every few seconds for as long as the program still answers. */
    private void endOnline() {
        long now = SystemClock.elapsedRealtime();
        if (onlineEndSentAt != 0 && now - onlineEndSentAt < 8_000) return;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) return;
        if (!runSetupCommand(new String[] {"offline"}, null)) return;
        onlineEndSentAt = now;
        onlinePrefs().edit().putBoolean("applied", false).apply();
    }

    private void shareFriendCode() {
        if (onlineSnapshot == null) return;
        Intent send = new Intent(Intent.ACTION_SEND).setType("text/plain")
            .putExtra(Intent.EXTRA_TEXT, getString(R.string.online_share_text, onlineSnapshot.code));
        try {
            startActivity(Intent.createChooser(send, getString(R.string.online_share)));
        } catch (ActivityNotFoundException | SecurityException blocked) {
            LauncherLog.event("online", "No share sheet: the friend code was copied instead");
            copyOnline(onlineSnapshot.code);
        }
    }

    private void copyOnline(String text) {
        ((ClipboardManager) getSystemService(CLIPBOARD_SERVICE)).setPrimaryClip(ClipData.newPlainText("Infinite Loop", text));
        Toast.makeText(this, R.string.online_copied, Toast.LENGTH_SHORT).show();
    }

    private void showAddFriendDialog() {
        LinearLayout body = w.column();
        EditText field = accountField(getString(R.string.online_add_hint));
        field.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        body.addView(field);
        showDialog(getString(R.string.online_add), body, getString(R.string.online_add_action), () -> {
            String code = OnlinePlay.friendCode(field.getText().toString());
            if (code == null) {
                field.setError(getString(R.string.online_add_invalid));
                return false;
            }
            if (onlineSnapshot != null && code.equals(onlineSnapshot.code)) {
                field.setError(getString(R.string.online_add_self));
                return false;
            }
            addFriend(code);
            return true;
        }, true, pal.ink);
    }

    private void addFriend(String code) {
        if (onlineAdding) return;
        onlineAdding = true;
        render();
        executeIfActive(onlineExecutor, () -> {
            OnlinePlay.Added added = OnlineLink.add(OnlineLink.PORT, code);
            postIfActive(() -> {
                onlineAdding = false;
                if (screen == Screen.ONLINE) render();
                if (added == null) {
                    showDialog(getString(R.string.online_add), getString(R.string.online_add_failed), getString(R.string.online_ok), null, true, false);
                    return;
                }
                // The game's own friend search takes this number; the request itself is sent there.
                String uid = String.valueOf(added.uid);
                showDialog(getString(added.answered ? R.string.online_add_found : R.string.online_add_saved),
                    getString(added.answered ? R.string.online_add_found_body : R.string.online_add_saved_body, uid),
                    getString(R.string.online_copy_uid), () -> copyOnline(uid), true, false);
            });
        });
    }

    private void setCustomServer(boolean checked) {
        // Turning it on without a usable address changes nothing (the field asks below); anything else restarts the relay.
        boolean changes = !checked || RuntimeState.origin(typedAddress().trim()) != null;
        if (changes && askBeforeClosingGame(GameGuard.Action.CUSTOM_SERVER, () -> setCustomServer(checked))) {
            render(); // the switch already moved: show the saved state while the question is open
            return;
        }
        commitAddress();
        if (checked && RuntimeState.origin(typedAddress().trim()) == null) {
            // Never on without a usable address: PLAY would only fail. The toggle stays off and the field asks.
            addressInsist = true;
            render();
            EditText field = addressField;
            if (field != null) {
                field.requestFocus();
                field.post(() -> ((android.view.inputmethod.InputMethodManager) getSystemService(INPUT_METHOD_SERVICE))
                    .showSoftInput(field, 0));
            }
            return;
        }
        getSharedPreferences("public-server", MODE_PRIVATE).edit().putBoolean("enabled", checked).apply();
        stopRelayVpn();
        errorText = null;
        render();
    }

    private void renderAccount() {
        addSubScreenBar(getString(R.string.set_account));
        boolean databaseUp = runtimeState.mode == RuntimeState.Mode.LOCAL && runtimeState.databasePassword != null;
        AccountScreen state = accountScreen(databaseUp);
        AccountGuard.Delete deletion = accountDeletion();
        boolean canDelete = deletion == AccountGuard.Delete.ALLOWED && !state.busy;
        // With the local server stopped, adding an account starts it: the database comes up with it.
        boolean startable = !databaseUp && !customServer() && !servicesReady();
        AccountView view = AccountView.of(state, databaseUp, customServer(), startDeadline != 0, startable);
        LogDetail.changed("account", "account-view", view.status + " " + state.status + " " + view.primary,
            "Account screen: " + view.status + " (" + state.status + "), main button " + view.primary);

        // One card: the account in use, which server keeps it, and what the list can do now.
        UiKit.Band card = w.card();
        int selected = playerNames.indexOf(playerCurrent);
        String current = selected >= 0 && selected < playerLabels.size() ? playerLabels.get(selected) : null;
        card.addView(w.cardTitle(current != null ? current : getString(R.string.account_none)));
        String server = customServer() ? getString(R.string.account_server_custom,
            getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "").trim())
            : getString(R.string.account_server_local);
        card.addView(w.caption(current != null ? getString(R.string.account_in_use) + " · " + server : server),
            w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        addAccountStatus(card, view, state);
        content.addView(card, w.cardParams());

        // The one main button: start the server when that is what the list waits for.
        LinearLayout body = w.actions();
        if (view.primary == AccountView.Primary.START_SERVER) {
            boolean idle = startDeadline == 0 && updatePhase == Phase.IDLE && !maintenanceRequested && !accountChanging && !accountDeleting;
            Button start = w.wide(UiKit.PRIMARY, getString(startDeadline != 0 ? (stopping ? R.string.stopping : R.string.starting)
                : R.string.start_server), this::startServerForAccounts);
            start.setEnabled(idle);
            body.addView(start);
        }
        if (body.getChildCount() > 0) {
            content.addView(body);
            content.addView(w.divider());
        }

        content.addView(w.section(getString(R.string.player)));
        SwipeRow.Group group = new SwipeRow.Group();
        content.addView(w.divider());
        for (int index = 0; index < playerNames.size(); index++) {
            String name = playerNames.get(index);
            String label = playerLabels.get(index);
            boolean isCurrent = name.equals(playerCurrent);
            // A row switches only while the server's database answers; otherwise the status line says what to do.
            LinearLayout row = w.radioRow(label, null, isCurrent, isCurrent || !state.rowsEnabled ? null : () -> selectPlayer(name));
            if (!isCurrent && !state.rowsEnabled) w.disabled(row);
            // The account in use cannot be deleted, so its row neither slides nor reacts to a long press.
            content.addView(isCurrent || !canDelete ? row
                : new SwipeRow(this, pal, w, row, getString(R.string.un_delete), group, () -> confirmDeleteAccount(name, label)));
            content.addView(w.divider());
        }
        // Rows that would slide to delete stay still while the game is connected; this line says why.
        if (deletion == AccountGuard.Delete.IN_GAME && playerNames.size() > 1) {
            LinearLayout why = padded(10);
            why.addView(w.paragraph(getString(R.string.account_delete_in_game), pal.sub));
            content.addView(why);
            content.addView(w.divider());
        }
        if (LauncherDebug.isEnabled(this) && databaseUp && selected >= 0) {
            LinearLayout edit = w.row(getString(R.string.account_edit), playerCurrent, pal.sub, w.chevronBox(), !state.rowsEnabled ? null : () -> {
                if (!accountChanging && !playerSyncing && !maintenanceRequested) {
                    showEditAccountDialog(playerUids.get(selected), playerNames.get(selected));
                }
            });
            if (!state.rowsEnabled) w.disabled(edit);
            content.addView(edit);
            content.addView(w.divider());
        }
        // Another server keeps its own accounts: nothing here can add one, so no row pretends it can (the card says so).
        if (!customServer()) {
            boolean addable = !state.busy && (databaseUp || startable);
            LinearLayout add = w.row(getString(R.string.account_add), databaseUp ? null : getString(R.string.account_needs_server), pal.sub,
                null, !addable ? null : () -> {
                    if (databaseUp) showAddAccountDialog();
                    else if (startable) startServerForAccounts();
                });
            if (!addable) w.disabled(add);
            content.addView(add);
            content.addView(w.divider());
        }
        content.addView(w.space(24));
    }

    private AccountScreen accountScreen(boolean databaseUp) {
        boolean creating = accountChanging && getSharedPreferences("account-operation", MODE_PRIVATE).contains("createExpires");
        return AccountScreen.of(playerSyncing, maintenanceRequested || accountDeleting,
            maintenanceRequested && maintenanceDelete != null || accountDeleting && maintenanceDeleting,
            creating, accountChanging, databaseUp, customServer(), startDeadline != 0, playerNames.size() > 1);
    }

    /**
     * The account card's status: what runs (with a slim progress bar while it waits) or what the list can do now, and
     * under it a just-created account's note.
     */
    private void addAccountStatus(LinearLayout card, AccountView view, AccountScreen state) {
        int message;
        switch (state.status) {
            case LOADING: message = R.string.account_status_loading; break;
            case OPENING: message = R.string.account_status_opening; break;
            case CREATING: message = R.string.account_status_creating; break;
            case DELETING: message = R.string.account_status_deleting; break;
            case CHANGING: message = R.string.account_status_changing; break;
            default:
                switch (view.status) {
                    case REMOTE: message = R.string.account_remote_managed; break;
                    case STARTING: message = stopping ? R.string.stopping : R.string.starting; break;
                    case READY: message = R.string.account_status_ready; break;
                    case START_TO_SWITCH: message = R.string.account_start_to_switch; break;
                    default: message = R.string.account_needs_server; break;
                }
        }
        w.addStatusLine(card, toneColor(view.tone), getString(message), toneTitle(view.tone), 18);
        LinearLayout lines = w.statusDetails();
        card.addView(lines);
        if (state.busy) {
            android.widget.ProgressBar progress = new android.widget.ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
            progress.setIndeterminate(true);
            progress.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
            lines.addView(progress, w.params(Widgets.MATCH, w.dp(4), 10, 0));
        }
        // The new account is in the list now: say so here too, not only on the home screen.
        if (notice != null && notice.equals(getString(R.string.account_created_select))) w.statusDetail(lines, notice, pal.ink);
    }

    /** The main screen's Start Server, from the account screen. */
    private void startServerForAccounts() {
        if (startDeadline != 0 || updatePhase != Phase.IDLE || maintenanceRequested || accountChanging || accountDeleting
            || customServer() || servicesReady()) return;
        lastTimedOut = false;
        errorText = null;
        notice = null;
        runTermuxStack(false);
        render();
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
        addLanguageOptions();
    }

    private void addLanguageOptions() {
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
        ShizukuState shizukuState = ShizukuState.of(shizuku, shizukuChecking, shizukuRunning, shizukuUnauthorized);

        int[] segStates = new int[3];
        if (!termuxInstalled || termuxDisabled || !termuxPerm || !termuxReady) {
            segStates[0] = termuxDisabled ? UiKit.STATE_BAD : UiKit.STATE_NOW;
            segStates[1] = UiKit.STATE_OFF;
            segStates[2] = UiKit.STATE_OFF;
        } else if (!shizuku || !Boolean.TRUE.equals(shizukuRunning)) {
            segStates[0] = UiKit.STATE_UP;
            segStates[1] = shizukuState == ShizukuState.CHECKING ? UiKit.STATE_BOOT
                : shizukuState == ShizukuState.STOPPED || shizukuState == ShizukuState.UNAUTHORIZED ? UiKit.STATE_BAD : UiKit.STATE_NOW;
            segStates[2] = UiKit.STATE_OFF;
        } else {
            segStates[0] = UiKit.STATE_UP;
            segStates[1] = UiKit.STATE_UP;
            segStates[2] = modBusy ? UiKit.STATE_BOOT : UiKit.STATE_NOW;
        }
        // Two checks in a row without an answer: Termux did not run them, so the row says to open Termux, as the button does.
        boolean shizukuNeedsTermux = shizukuState.next(shizukuNoAnswers) == ShizukuState.Next.OPEN_TERMUX;
        String shizukuSub = shizukuNeedsTermux ? getString(R.string.mod_shizuku_no_answer_termux) : shizukuStatusText(shizukuState);
        int shizukuColor = toneText(shizukuState.tone());
        SharedPreferences prefs = getSharedPreferences("client-mods", MODE_PRIVATE);
        String modGame = clientPackage(selectedRegion());
        // The MODs switched on, in screen order; null while the MOD list has not been read yet.
        List<String> selectedNow = modsOn(modGame);
        ModSelection.Applied appliedNow = appliedMods();
        // The MOD files are newer than what was built into the game: the card says so and the button reads "Update MODs".
        boolean outdatedNow = !modBusy && selectedNow != null && modsOutdated(appliedNow);
        // The list is read whenever the screen asks for it (opened, back from Termux, after a MOD change) and can be read.
        if (termuxReady && modListState == ModListState.IDLE) ui.post(this::readModList);

        String primaryLabel;
        // Another job that changes the same files, or holds the same lock, comes first; the line under the button says which.
        ModFlow.Wait wait = modWait();
        boolean primaryEnabled = wait == ModFlow.Wait.NONE;
        Runnable primaryAction;
        int waitLine = 0;
        boolean primaryInstallsShizuku = false;
        // The step the screen offers, for the log: an exported log then says where a user stopped on the way to "Apply".
        String modStep;
        if (modBusy) {
            modStep = "busy " + (modRestoring ? "restoring" : "applying");
            // The running command's own progress, whatever Termux or Shizuku report meanwhile: its answer decides.
            primaryLabel = getString(modLabelRes);
            primaryAction = () -> { };
        } else if (!termuxInstalled) {
            modStep = "install Termux";
            primaryLabel = stripNumber(getString(R.string.step_termux_missing));
            primaryEnabled &= canInstallAppUpdate();
            primaryAction = () -> installDependency(Dependencies.Kind.TERMUX);
        } else if (termuxDisabled) {
            modStep = "enable Termux (disabled in Android settings)";
            primaryLabel = getString(R.string.mod_step_termux_enable);
            primaryAction = () -> openAppSettings(TERMUX_PACKAGE);
        } else if (!termuxPerm) {
            modStep = "allow Termux commands (" + TERMUX_RUN_PERMISSION + " not granted)";
            primaryLabel = getString(R.string.mod_step_termux_perm);
            primaryAction = this::requestTermuxPermissionWithFallback;
        } else if (!termuxReady) {
            modStep = "finish setup (Termux answered " + termuxStatusReady + (termuxStatusAssumed ? ", assumed" : "")
                + ", server installed " + runtimeStatusInstalled + ")";
            primaryLabel = getString(R.string.mod_step_finish_setup);
            primaryAction = () -> {
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", false).apply();
                backStack.clear();
                screen = Screen.MAIN;
                refreshWizard();
            };
        } else if (!shizuku) {
            modStep = "install Shizuku";
            primaryLabel = dependencyBusy ? dependencyStatus : getString(R.string.install_shizuku);
            primaryEnabled &= canInstallAppUpdate();
            primaryAction = () -> installDependency(Dependencies.Kind.SHIZUKU);
            primaryInstallsShizuku = true;
        } else if (shizukuChecking) {
            modStep = "checking Shizuku";
            primaryLabel = getString(R.string.shizuku_checking);
            primaryEnabled = false;
            primaryAction = () -> { };
        } else if (shizukuNeedsTermux) {
            // Termux ran none of the last checks (a phone that keeps it from starting in the background): opening it once
            // lets it run commands, and the check is asked again when the user comes back (onStart).
            modStep = "open Termux (" + shizukuNoAnswers + " Shizuku checks without an answer)";
            primaryLabel = getString(R.string.fix_open_termux);
            primaryAction = () -> {
                LauncherLog.event("mod", "MOD screen opens Termux after " + shizukuNoAnswers + " unanswered Shizuku checks");
                shizukuRecheck = true;
                runFix(ErrorHints.Fix.OPEN_TERMUX);
            };
        } else if (shizukuState == ShizukuState.UNKNOWN) {
            modStep = "check Shizuku again (no answer)";
            // No answer is not a refusal: the cause may be Termux, so ask again instead of sending the user to Shizuku.
            primaryLabel = getString(R.string.wiz_recheck);
            primaryAction = () -> { shizukuPrompt = true; checkShizuku(); };
        } else if (shizukuState != ShizukuState.RUNNING) {
            modStep = "open Shizuku (" + shizukuState + ")";
            primaryLabel = getString(shizukuState == ShizukuState.STOPPED ? R.string.mod_step_shizuku_open : R.string.mod_step_shizuku_allow);
            primaryAction = this::launchShizuku;
        } else {
            waitLine = ModFlow.waitMessage(wait);
            // A failure whose fix must come first (start Shizuku, free space, install the server again...): that fix is the
            // one button, since applying again before it would fail the same way. Tapping it takes the error away, so the
            // button reads "Try again" once the user is back.
            ErrorHints.Fix leading = errorText != null && errorText == errorFixText && ModFlow.fixLeads(errorFix)
                ? errorFix : ErrorHints.Fix.NONE;
            if (leading != ErrorHints.Fix.NONE) {
                modStep = "fix " + leading + " first (error " + lastErrorCode + ")";
                primaryLabel = getString(fixLabel(leading));
                primaryAction = () -> {
                    LauncherLog.event("mod", "MOD screen main button runs the fix " + leading + " of error " + lastErrorCode);
                    errorText = null;
                    render();
                    runFix(leading);
                };
            } else if (selectedNow == null && modListState != ModListState.FAILED) {
                // Nothing to choose from yet: the switches below appear when the list is read (a second or two); the card
                // says so.
                modStep = "reading the MOD list";
                primaryLabel = getString(modLabelRes);
                primaryEnabled = false;
                primaryAction = () -> { };
            } else if (selectedNow == null) {
                modStep = "read the MOD list again (the last read failed)";
                primaryLabel = getString(R.string.ex_retry);
                primaryAction = () -> {
                    errorText = null;
                    wantModList();
                    readModList();
                };
            } else if (ModFlow.nothingToApply(selectedNow, appliedNow)) {
                // Every switch is off and nothing is applied: "Apply" would end in "Applied" with nothing changed.
                modStep = "turn on a MOD (every switch is off, nothing applied)";
                primaryLabel = getString(modLabelRes);
                primaryEnabled = false;
                primaryAction = () -> { };
                if (waitLine == 0) waitLine = R.string.mod_turn_one_on;
            } else {
                modStep = (outdatedNow ? "update" : "apply") + " (" + (wait == ModFlow.Wait.NONE ? "ready" : "waiting for " + wait) + ")";
                primaryLabel = getString(outdatedNow ? R.string.mods_update : modLabelRes);
                // What is on when the button is pressed: a switch may have changed since this screen was built.
                primaryAction = () -> {
                    List<String> chosen = modsOn(modGame);
                    if (chosen != null) runTermuxMods(new ModSelection(chosen));
                };
            }
        }
        ModView.Need need = !termuxInstalled || termuxDisabled || !termuxPerm ? ModView.Need.TERMUX
            : !termuxReady ? ModView.Need.SETUP : shizukuState != ShizukuState.RUNNING ? ModView.Need.SHIZUKU : ModView.Need.NONE;
        // A list that could not be read is not "reading": the card then says nothing is applied yet, under the error.
        List<String> viewSelected = selectedNow != null || modListState != ModListState.FAILED ? selectedNow : new ArrayList<>();
        ModView view = ModView.of(modBusy, modRestoring, need, errorText != null, viewSelected,
            selectedNow == null && modListState == ModListState.FAILED ? null : appliedNow, outdatedNow);
        LogDetail.changed("mod", "mod-step", modStep + "|" + primaryEnabled + "|" + view.status, "MOD screen step: " + modStep
            + (primaryEnabled ? "" : " (button disabled)") + ", card " + view.status + "; Shizuku " + shizukuState + " (checked "
            + (shizukuCheckedAt == 0 ? "never" : (SystemClock.elapsedRealtime() - shizukuCheckedAt) / 1000 + " s ago") + ")");

        // One card: which game the MODs are for, the steps before applying them, and what is true now.
        UiKit.Band card = w.card();
        RegionProfile region = selectedRegion();
        card.addView(w.caption(gameLine(region, gameInfo(clientPackage(region)))));
        UiKit.Chain chain = new UiKit.Chain(this, pal);
        chain.set(new String[] {getString(R.string.mod_seg_termux), getString(R.string.mod_seg_shizuku), getString(R.string.mod_seg_apply)},
            segStates, new float[] {-1f, -1f, -1f});
        card.addView(chain, w.params(Widgets.MATCH, Widgets.WRAP, 12, 0));
        addModStatus(card, view, shizukuSub, shizukuColor);
        if (modBusy && modProgressPhase != 0) {
            TextView progress = w.paragraph(getString(R.string.mod_progress_phase, getString(modProgressPhase)), pal.sub);
            progress.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            card.addView(progress, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));
        }
        content.addView(card, w.cardParams());

        LinearLayout actions = w.actions();
        Button apply = w.wide(UiKit.PRIMARY, primaryLabel, primaryAction);
        apply.setEnabled(primaryEnabled);
        if (primaryInstallsShizuku && dependencyBusy) dependencyButton = apply;
        actions.addView(apply);
        if (waitLine != 0) {
            TextView reason = w.paragraph(getString(waitLine), pal.sub);
            reason.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            actions.addView(reason, w.params(Widgets.MATCH, Widgets.WRAP, 2, 0));
        }
        if (modTermuxSilent()) {
            // Termux answered none of the last MOD checks: the wait goes on (its answer may still come), and opening Termux is
            // the one thing to do; the main button above stays disabled while the command is awaited.
            TextView silent = w.paragraph(getString(R.string.mod_termux_silent), pal.sub);
            silent.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            actions.addView(silent, w.params(Widgets.MATCH, Widgets.WRAP, 12, 0));
            actions.addView(w.small(getString(R.string.fix_open_termux), this::openTermuxForModCheck), w.params(Widgets.WRAP, Widgets.WRAP, 8, 0));
        }
        content.addView(actions);

        // The switches only save a choice; the button above applies them.
        addModSwitches(prefs, modGame, selectedNow);

        // Quieter rows: Shizuku's own state (a tap checks it again, or installs it), and where the MOD files are kept.
        content.addView(w.section(getString(R.string.mod_section_more)));
        content.addView(w.divider());
        LinearLayout shizukuRow = w.row("Shizuku", shizuku || !dependencyBusy ? shizukuSub : dependencyStatus, shizukuColor,
            w.chevronBox(), shizuku ? () -> { shizukuPrompt = true; checkShizuku(); } : () -> installDependency(Dependencies.Kind.SHIZUKU));
        if (!shizuku && !canInstallAppUpdate()) w.disabled(shizukuRow);
        content.addView(shizukuRow);
        if (dependencyBusy) content.addView(thinBar("dependency", dependencyFraction));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.open_lua_folder), getString(R.string.mod_folder_where), pal.sub, w.iconBox(UiKit.Icon.FOLDER, pal.sub),
            () -> openFolder("Download/InfiniteLoop/mod-staging")));
        content.addView(w.divider());
        content.addView(w.space(24));
    }

    /** The MOD card's status: a coloured dot with what is true now, and under it the error's fix or Shizuku's state. */
    private void addModStatus(LinearLayout card, ModView view, String shizukuSub, int shizukuColor) {
        String title;
        switch (view.status) {
            case APPLYING: title = getString(R.string.mod_status_applying); break;
            case RESTORING: title = getString(R.string.mod_status_restoring); break;
            case PROBLEM: title = errorText; break;
            case NEEDS_TERMUX: title = getString(R.string.mod_status_needs_termux); break;
            case NEEDS_SETUP: title = getString(R.string.mod_status_needs_setup); break;
            case NEEDS_SHIZUKU: title = getString(R.string.mod_status_needs_shizuku); break;
            case READING_LIST: title = getString(R.string.mod_list_reading); break;
            case NOT_APPLIED: title = getString(R.string.mods_not_applied); break;
            case APPLIED: {
                List<String> on = new ArrayList<>();
                for (String id : view.on) on.add(modName(id));
                title = getString(R.string.mod_status_applied, String.join(" · ", on));
                break;
            }
            case OUTDATED: title = getString(R.string.mods_outdated); break;
            default: title = getString(R.string.mod_status_none);
        }
        TextView status = w.addStatusLine(card, toneColor(view.tone), title, toneTitle(view.tone), 18);
        LinearLayout lines = w.statusDetails();
        card.addView(lines);
        // The error's own fix button (unless the main button is that fix), and long press to copy its report.
        if (view.status == ModView.Status.PROBLEM) addErrorFix(lines, status);
        if (view.status == ModView.Status.NEEDS_SHIZUKU) w.statusDetail(lines, shizukuSub, shizukuColor == pal.up ? pal.sub : shizukuColor);
        if (lines.getChildCount() > 0) {
            // addErrorFix gives its button a bottom margin for a list; in the card it sits under the message instead.
            View first = lines.getChildAt(0);
            if (first instanceof Button) {
                LinearLayout.LayoutParams params = (LinearLayout.LayoutParams) first.getLayoutParams();
                params.topMargin = w.dp(10);
                params.bottomMargin = 0;
            }
        }
    }

    /**
     * One switch per MOD the game can take: the bundled MODs first, then the player's own from Termux's Mods folder. The
     * always-installed core MOD is never listed. Nothing shows until the runtime's list was read once.
     */
    private void addModSwitches(SharedPreferences prefs, String gamePackage, List<String> selected) {
        ModCatalog catalog = modCatalog();
        content.addView(w.divider());
        content.addView(w.section(getString(R.string.mod_section_choose)));
        content.addView(w.divider());
        if (catalog == null || selected == null) {
            if (modListState != ModListState.FAILED) {
                content.addView(w.paragraph(getString(R.string.mod_list_reading), pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 8, 8));
                content.addView(w.divider());
            }
            return;
        }
        List<ModCatalog.Entry> own = new ArrayList<>();
        int shown = 0;
        for (ModCatalog.Entry entry : catalog.entries) {
            if (!ModCatalog.availableFor(entry.id, gamePackage)) continue;
            if (!entry.bundled) {
                own.add(entry);
                continue;
            }
            content.addView(modToggle(entry, prefs, selected.contains(entry.id)));
            content.addView(w.divider());
            shown++;
        }
        if (!own.isEmpty()) {
            content.addView(w.section(getString(R.string.mod_section_own)));
            content.addView(w.divider());
            for (ModCatalog.Entry entry : own) {
                content.addView(modToggle(entry, prefs, selected.contains(entry.id)));
                content.addView(w.divider());
                shown++;
            }
        }
        if (shown == 0) {
            content.addView(w.paragraph(getString(R.string.mod_list_empty), pal.sub), w.params(Widgets.MATCH, Widgets.WRAP, 8, 8));
            content.addView(w.divider());
        }
    }

    /**
     * A MOD switch. It only saves the choice; nothing is applied until the apply button runs. While a MOD command runs
     * the switches are locked, so the screen keeps showing that command's progress.
     */
    private View modToggle(ModCatalog.Entry entry, SharedPreferences prefs, boolean checked) {
        LinearLayout row = w.toggleRow(modName(entry.id), modDescription(entry), checked, on -> {
            if (modBusy) {
                render();
                return;
            }
            prefs.edit().putBoolean(ModChoice.key(entry.id), on).apply();
            LauncherLog.event("mod", "MOD switch " + entry.id + (entry.bundled ? "" : " (player's own)") + " set to " + on
                + " (not applied until Apply)");
            modLabelRes = R.string.apply_mods;
            render();
        });
        // Dimmed and read as disabled like every other row that cannot be used now.
        return modBusy ? w.disabled(row) : row;
    }

    /** The name the MOD screen shows: the launcher's own translation for a bundled MOD it knows, else its mod.json name. */
    private String modName(String id) {
        ModCatalog catalog = modCatalog();
        ModCatalog.Entry entry = catalog == null ? null : catalog.find(id);
        if (entry == null || entry.bundled) {
            switch (id) {
                case ModCatalog.GM_MENU: return getString(R.string.gm_menu);
                case "ascnet-menu": return getString(R.string.mod_ascnet_menu);
                case "arena-forge": return getString(R.string.mod_arena_forge);
                case ModCatalog.HIDDEN_COATINGS: return getString(R.string.mod_hidden_coatings);
                case ModCatalog.BABYLONIA_SOCIAL: return getString(R.string.mod_babylonia_social);
                case ModCatalog.CLASSIC_LOBBY: return getString(R.string.mod_classic_lobby);
                default: break;
            }
        }
        return entry == null ? id : entry.name;
    }

    private String modDescription(ModCatalog.Entry entry) {
        if (entry.bundled) {
            switch (entry.id) {
                case ModCatalog.GM_MENU: return getString(R.string.mod_gm_menu_desc);
                case "ascnet-menu": return getString(R.string.mod_ascnet_menu_desc);
                case "arena-forge": return getString(R.string.mod_arena_forge_desc);
                case ModCatalog.HIDDEN_COATINGS: return getString(R.string.mod_hidden_coatings_desc);
                case ModCatalog.BABYLONIA_SOCIAL: return getString(R.string.mod_babylonia_social_desc);
                case ModCatalog.CLASSIC_LOBBY: return getString(R.string.mod_classic_lobby_desc);
                default: break;
            }
        }
        return entry.description.isEmpty() ? (entry.bundled ? null : getString(R.string.mod_own_desc)) : entry.description;
    }

    /** The MOD list read last, from this run or saved by an earlier one; null when none was ever read. */
    private ModCatalog modCatalog() {
        if (modCatalog == null && !modCatalogCacheRead) {
            modCatalogCacheRead = true;
            modCatalog = ModCatalog.parse(getSharedPreferences("client-mods", MODE_PRIVATE).getString("catalog", null));
            if (modCatalog != null) LauncherLog.event("mod", "MOD list from the last read: " + modCatalog.describe());
        }
        return modCatalog;
    }

    /** The MODs switched on for this game, in screen order; null while the MOD list has not been read. */
    private List<String> modsOn(String gamePackage) {
        ModCatalog catalog = modCatalog();
        if (catalog == null) return null;
        SharedPreferences prefs = getSharedPreferences("client-mods", MODE_PRIVATE);
        Map<String, Boolean> saved = new java.util.HashMap<>();
        for (Map.Entry<String, ?> entry : prefs.getAll().entrySet()) {
            String id = ModChoice.idOfKey(entry.getKey());
            if (id != null && entry.getValue() instanceof Boolean) saved.put(id, (Boolean) entry.getValue());
        }
        if (!prefs.getBoolean(ModChoice.MIGRATED_KEY, false)) {
            // Once: the earlier GM and Lua switches become one switch per listed MOD. A MOD listed later starts off.
            boolean legacyGm = prefs.getBoolean("gm", false);
            boolean legacyLua = prefs.getBoolean("lua", false);
            Map<String, Boolean> moved = ModChoice.migration(catalog.entries, saved, legacyGm, legacyLua);
            SharedPreferences.Editor edit = prefs.edit().putBoolean(ModChoice.MIGRATED_KEY, true);
            for (Map.Entry<String, Boolean> entry : moved.entrySet()) edit.putBoolean(ModChoice.key(entry.getKey()), entry.getValue());
            edit.apply();
            saved.putAll(moved);
            LauncherLog.event("mod", "MOD switches set from the earlier GM/Lua switches (gm=" + legacyGm + ", lua=" + legacyLua
                + "): " + moved + "; a MOD listed from now on starts off");
        }
        List<String> on = new ArrayList<>();
        for (String id : catalog.ids(gamePackage)) if (ModChoice.on(saved.get(id))) on.add(id);
        return on;
    }

    /** The list is read again the next time the MOD screen shows (unless a read is under way). */
    private void wantModList() {
        if (modListState != ModListState.READING) modListState = ModListState.IDLE;
    }

    /** Asks the runtime for its MOD list ({@code setup.sh mod-list}); the answer arrives as MOD_LIST_ACTION. */
    private void readModList() {
        boolean inFlight = modListState == ModListState.READING && SystemClock.elapsedRealtime() - modListAskedAt < MOD_LIST_TIMEOUT_MS;
        if (inFlight) return;
        if (!installed(TERMUX_PACKAGE) || packageDisabled(TERMUX_PACKAGE) || !runtimeStatusInstalled
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            // The MOD screen shows that step first; the list is read once it is done.
            modListState = ModListState.IDLE;
            return;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", new String[] {SETUP_PATH, "mod-list"});
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop MOD list");
        long operationId = SystemClock.elapsedRealtimeNanos();
        Intent result = new Intent(MOD_LIST_ACTION).putExtra("operationId", operationId);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
        try {
            if (startForegroundService(command) == null) {
                logDispatch(MOD_LIST_ACTION, command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS"), false,
                    "startForegroundService returned null");
                modListFailed("Termux service not found");
                return;
            }
            logDispatch(MOD_LIST_ACTION, command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS"), true, null);
            modListState = ModListState.READING;
            modListOperation = operationId;
            modListAskedAt = SystemClock.elapsedRealtime();
            ui.postDelayed(() -> {
                if (modListState == ModListState.READING && modListOperation == operationId) {
                    LauncherLog.event("timer", "MOD list got no answer after " + MOD_LIST_TIMEOUT_MS / 1000 + " s (a late answer is still used)");
                    modListFailed("Termux did not answer the MOD list request");
                }
            }, MOD_LIST_TIMEOUT_MS);
        } catch (RuntimeException error) {
            logThrowable("termux", "MOD list request not sent", error);
            modListFailed(ErrorHints.describe(error));
        }
        if (screen == Screen.MOD) render();
    }

    /** The list could not be read: with an earlier list the screen goes on with it; without one it says what to do. */
    private void modListFailed(String detail) {
        modListState = ModListState.FAILED;
        boolean older = ModCatalog.olderRuntime(detail);
        LauncherLog.event("mod", "MOD list not read: " + clip(detail, 300) + (older ? " (an older server: update it)" : "")
            + (modCatalog() == null ? "" : "; the last list read stays in use"));
        // Said on the MOD screen only: elsewhere nothing waits for the list, and opening that screen reads it again.
        if (screen == Screen.MOD && (modCatalog() == null || older)) reportError("MOD_LIST", detail);
        else if (screen == Screen.MOD) render();
        maybeRefreshMods();
    }

    /** What the launcher's own records say is applied to the selected game, against the MOD switches. */
    private ModSelection.Applied appliedMods() {
        String gamePackage = clientPackage(selectedRegion());
        SharedPreferences state = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        boolean buildChanged;
        try {
            android.content.pm.PackageInfo info = getPackageManager().getPackageInfo(gamePackage, 0);
            long version = state.getLong(gamePackage + ".version", -1);
            buildChanged = version >= 0 && (version != info.getLongVersionCode()
                || state.getLong(gamePackage + ".installed", -1) != info.firstInstallTime);
        } catch (PackageManager.NameNotFoundException missing) {
            buildChanged = true;
        }
        ModCatalog catalog = modCatalog();
        String record = state.getString(gamePackage + ".modIds", null);
        String legacy = state.getString(gamePackage + ".mods", null);
        List<String> appliedIds = ModChoice.applied(record, legacy, catalog == null ? null : catalog.legacyLuaIds(gamePackage));
        String appliedState = state.getString(gamePackage, null);
        if (pendingFromEarlierInstall(gamePackage, state)) {
            appliedState = null;
            buildChanged = true;
        }
        List<String> selected = modsOn(gamePackage);
        ModSelection.Applied applied = selected != null ? ModSelection.applied(appliedState, appliedIds, buildChanged, selected)
            // No list read yet (settings opened first after an update): what the records name, compared with nothing.
            : ModSelection.PENDING.equals(appliedState) ? new ModSelection.Applied(new ArrayList<>(), true, false)
            : new ModSelection.Applied(buildChanged || appliedIds == null ? new ArrayList<>() : appliedIds, false, appliedIds != null);
        LogDetail.changed("mod", "mods-applied", applied.mods + "|" + applied.notApplied + "|" + selected,
            "MODs applied per record: " + (applied.mods.isEmpty() ? "none" : String.join(", ", applied.mods))
                + (appliedIds == null ? " (MOD record unknown" + (record == null && legacy != null ? ": an earlier Lua switch, MOD list not read)" : ")") : "")
                + (buildChanged ? " (game changed since)" : "")
                + (!buildChanged && ModSelection.leftoverConnection(appliedState) ? " (an older server connection MOD is still in the game's files)" : "")
                + (selected == null ? "; switches not known yet (MOD list not read)"
                    : applied.notApplied ? "; the switches (" + (selected.isEmpty() ? "none" : String.join(", ", selected)) + ") are NOT applied yet"
                    : "; matches the switches"));
        return applied;
    }

    /** What a MOD apply or restore waits for before it may start (the same answer disables its buttons and guards the command). */
    private ModFlow.Wait modWait() {
        return ModFlow.waitFor(modBusy, updatePhase != Phase.IDLE, unBusy != 0, clientCdnApplying != null || clientCdnWorking != null,
            officialApkWorking || officialApkState().getInt("session", -1) >= 0, dependencyBusy || runtimeMetadataChecking);
    }

    /**
     * The saved MOD state is "pending" for an earlier install of the game: it was uninstalled and installed again since,
     * which deleted the files the unfinished MOD change may have left half changed.
     */
    private boolean pendingFromEarlierInstall(String gamePackage, SharedPreferences state) {
        String saved = state.getString(gamePackage, null);
        if (!ModSelection.PENDING.equals(saved)) return false;
        try {
            long installed = getPackageManager().getPackageInfo(gamePackage, 0).firstInstallTime;
            return ModFlow.effectiveState(saved, state.getLong(gamePackage + ".pendingInstalled", -1), installed) == null;
        } catch (PackageManager.NameNotFoundException missing) {
            return false;
        }
    }

    /** The Shizuku row's status line; "no answer" stays apart from "Termux not allowed". */
    private String shizukuStatusText(ShizukuState state) {
        switch (state) {
            case MISSING: return getString(R.string.shizuku_missing);
            case CHECKING: return getString(R.string.shizuku_checking);
            case RUNNING: return getString(R.string.shizuku_running);
            case STOPPED: return getString(R.string.shizuku_stopped);
            case UNAUTHORIZED: return getString(R.string.shizuku_unauthorized);
            default: return getString(R.string.shizuku_no_answer);
        }
    }

    // The custom server is a layer over the selected region: the region keeps choosing the client, and
    // the relay points its server list at the address below. When it is on, starting the server runs the relay only.
    private boolean customServer() {
        return getSharedPreferences("public-server", MODE_PRIVATE).getBoolean("enabled", false);
    }

    private String customAddress() {
        String value = getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "").trim();
        return RuntimeState.origin(value);
    }

    /** The address the region screen shows: what is being typed, else the saved one. */
    private String typedAddress() {
        return addressDraft != null ? addressDraft
            : getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "");
    }

    private boolean addressHintShown() {
        String text = typedAddress().trim();
        return RuntimeState.origin(text) == null && (!text.isEmpty() || addressInsist || customServer());
    }

    /**
     * Saves the typed address once typing ends (done, focus leaving, leaving the screen or the app), and only if it is
     * usable, or empty while the custom server is off. A running relay stops only when the address it serves changed.
     */
    private void commitAddress() {
        commitAddress(true);
    }

    /**
     * {@code mayAsk}: false when the launcher is going to the background, where no question can be answered: a change
     * that would close the running game then stays typed, unsaved, and is asked about when typing ends next time.
     */
    private void commitAddress(boolean mayAsk) {
        if (addressDraft == null) return;
        String text = addressDraft.trim();
        SharedPreferences prefs = getSharedPreferences("public-server", MODE_PRIVATE);
        boolean enabled = prefs.getBoolean("enabled", false);
        if (RuntimeState.origin(text) == null && !(text.isEmpty() && !enabled)) return;
        if (text.equals(prefs.getString("address", "").trim())) return;
        boolean relayChanges = enabled && !java.util.Objects.equals(customAddress(), RuntimeState.origin(text));
        if (relayChanges && !mayAsk && GameProxyVpnService.isConnected()) {
            LauncherLog.event("guard", "Custom server address left unsaved while the app goes to the background: it would close the running game");
            return;
        }
        // "Cancel" puts the saved address back in the field: nothing changed.
        if (relayChanges && askBeforeClosingGame(GameGuard.Action.ADDRESS, () -> saveAddress(text), () -> {
            addressDraft = null;
            if (screen == Screen.REGION) render();
        })) return;
        saveAddress(text);
    }

    private void saveAddress(String text) {
        SharedPreferences prefs = getSharedPreferences("public-server", MODE_PRIVATE);
        if (text.equals(prefs.getString("address", "").trim())) return;
        String before = customAddress();
        prefs.edit().putString("address", text).apply();
        if (errorFix == ErrorHints.Fix.SERVER_ADDRESS && errorText != null && errorText == errorFixText) errorText = null;
        if (prefs.getBoolean("enabled", false) && !java.util.Objects.equals(before, customAddress())) {
            record("Custom server address changed");
            stopRelayVpn();
        }
    }

    // Counts the server as ready when the services this mode needs are up.
    private boolean servicesReady() {
        if (!runtimeState.matches(customServer(), customAddress()) || !outboundProxyApplied()) return false;
        // Switched on since the server started: the next PLAY starts it again with online play.
        if (!customServer() && onlineWanted() && !onlineApplied()) return false;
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
        // One card: which server this is, its state as the home screen says it, and each of its parts.
        UiKit.Band card = w.card();
        boolean custom = customServer();
        card.addView(w.cardTitle(getString(custom ? R.string.custom_server : R.string.diag_card_local)));
        String where = custom ? getSharedPreferences("public-server", MODE_PRIVATE).getString("address", "").trim() : currentVersion();
        if (!where.isEmpty()) card.addView(w.caption(where), w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        StatusTone tone = SummaryTone.server(updatePhase != Phase.IDLE || startDeadline != 0, lastTimedOut, onlineServices < 0,
            servicesReady(), onlineServices > 0 && !remoteStopped());
        w.addStatusLine(card, toneColor(tone), getString(headlineRes()), toneTitle(tone), 18);
        LinearLayout parts = w.statusDetails();
        String[] names = chainNames();
        boolean starting = startDeadline != 0 && !stopping;
        for (int group = 0; group < names.length; group++) {
            DiagnosticsView.Part part = DiagnosticsView.part(onlineServices >= 0, groupUp(group), starting, lastTimedOut);
            int words;
            switch (part) {
                case CHECKING: words = R.string.diag_part_unknown; break;
                case UP: words = R.string.diag_part_up; break;
                case STARTING: words = R.string.diag_part_starting; break;
                default: words = R.string.diag_part_down; break;
            }
            w.addFactLine(parts, toneColor(DiagnosticsView.tone(part)), getString(words, names[group]));
        }
        card.addView(parts, w.params(Widgets.MATCH, Widgets.WRAP, 4, 0));
        content.addView(card, w.cardParams());

        // The one main button: run the checks and say the next step; stopping the server is the quieter second.
        LinearLayout body = w.actions();
        body.addView(w.wide(UiKit.PRIMARY, getString(R.string.run_diag), () -> {
            checkServices();
            showDiagnosticsSummary();
        }));
        if (runtimeState.canStop(startDeadline != 0 || updatePhase != Phase.IDLE || accountDeleting || accountChanging || maintenanceRequested,
                playStep != 0, onlineServices)) {
            body.addView(w.wide(UiKit.OUTLINE, getString(R.string.stop_server), this::stopServerByUser));
        }
        content.addView(body);
        content.addView(w.divider());
        // The logs to send to whoever helps, and removing everything: quieter rows under the checks.
        content.addView(w.row(getString(R.string.export_logs), null, pal.sub, w.iconBox(UiKit.Icon.TRAY, pal.sub),
            () -> go(Screen.EXPORT)));
        content.addView(w.divider());
        content.addView(w.row(getString(R.string.set_uninstall), null, pal.sub, w.chevronBox(),
            () -> go(Screen.UNINSTALL)));
        content.addView(w.divider());
        content.addView(w.space(24));
    }

    /** What works, what does not and the one next step, in plain words; the English details go to the exported logs. */
    private void showDiagnosticsSummary() {
        DiagnosticsSummary.State state = new DiagnosticsSummary.State();
        state.termuxInstalled = installed(TERMUX_PACKAGE);
        state.termuxDisabled = state.termuxInstalled && packageDisabled(TERMUX_PACKAGE);
        state.termuxPermission = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
        state.termuxReady = termuxStatusReady;
        state.runtimeInstalled = termuxStatusReady && runtimeStatusInstalled;
        state.clientInstalled = installed(clientPackage(selectedRegion()));
        state.customServer = customServer();
        state.servicesKnown = onlineServices >= 0;
        for (int part = 0; part < state.partsUp.length; part++) state.partsUp[part] = groupUp(part);
        state.updating = updatePhase != Phase.IDLE;
        state.starting = startDeadline != 0;
        state.stopping = stopping;
        state.ready = servicesReady();
        state.partial = onlineServices > 0 && !state.ready && !remoteStopped();
        state.timedOut = lastTimedOut;
        DiagnosticsSummary summary = DiagnosticsSummary.of(state);
        StringBuilder text = new StringBuilder();
        for (DiagnosticsSummary.Line line : summary.lines) {
            text.append(line.mark == DiagnosticsSummary.Mark.OK ? "✓ " : line.mark == DiagnosticsSummary.Mark.PROBLEM ? "✕ " : "• ");
            text.append(line.part == 0 ? getString(line.text) : getString(line.text, getString(line.part))).append('\n');
        }
        DiagnosticsSummary.Next next = summary.next;
        String step = next.arg == 0 ? getString(next.text) : getString(next.text, getString(next.arg));
        text.append('\n').append(getString(R.string.diag_next, step));
        DiagnosticsInput diagnosticsInput = diagnosticsInput();
        executeIfActive(executor, () -> record("Diagnostics: next " + next + "\n" + diagnosticsText(diagnosticsInput)));
        TextView message = w.paragraph(text.toString(), pal.sub);
        message.setPadding(0, w.dp(12), w.dp(8), w.dp(8));
        if (next.action == 0) {
            showDialog(getString(R.string.diagnostics), message, getString(R.string.ok), () -> true, false, pal.ink);
            return;
        }
        ErrorHints.Fix fix = next.fix;
        showDialog(getString(R.string.diagnostics), message, getString(next.action), () -> {
            if (fix != ErrorHints.Fix.NONE) runFix(fix);
            else {
                backStack.clear();
                screen = Screen.MAIN;
                render();
            }
            return true;
        }, true, pal.ink);
    }

    private void openExport() {
        if (exportPhase == 1) return;
        if (exportPhase != 0) exportPhase = 0;
        exportSizes = null;
        Uri folder = savedLogFolder();
        if (folder == null) return;
        DiagnosticsInput diagnostics = diagnosticsInput();
        executeIfActive(executor, () -> {
            String appText = diagnosticsText(diagnostics) + launcherLogText();
            long[] sizes = LogZip.sizes(getContentResolver(), folder, appText);
            postIfActive(() -> {
                exportSizes = sizes;
                if (screen == Screen.EXPORT) render();
            });
        });
    }

    private void renderExport() {
        addSubScreenBar(getString(R.string.ex_title));
        boolean written = exportResult != null;
        ExportView view = ExportView.of(exportPhase, exportStep, written, written ? exportResult.failures : 0);
        LogDetail.changed("export", "export-view", view.status + " " + view.primary,
            "Export screen: " + view.status + ", main button " + view.primary);

        // One card: what the export does now (or did), with the written zip's name, size and where it went.
        UiKit.Band card = w.card();
        String title;
        switch (view.status) {
            case COLLECTING: title = getString(R.string.collecting_log); break;
            case WRITING: title = getString(R.string.ex_writing); break;
            case FAILED: title = getString(R.string.ex_failed); break;
            case DONE: case PARTIAL: title = getString(R.string.ex_done); break;
            default: title = getString(R.string.ex_includes); break;
        }
        w.addStatusLine(card, toneColor(view.tone), title, toneTitle(view.tone), 0);
        LinearLayout lines = w.statusDetails();
        card.addView(lines);
        if (view.status == ExportView.Status.DONE || view.status == ExportView.Status.PARTIAL) {
            TextView name = w.mono(exportResult.name, 12, pal.ink);
            lines.addView(name, w.params(Widgets.MATCH, Widgets.WRAP, 8, 0));
            w.statusDetail(lines, LogZip.size(exportResult.size) + " · Download/InfiniteLoop", pal.sub);
            if (view.status == ExportView.Status.PARTIAL) w.statusDetail(lines, getString(R.string.ex_partial, exportResult.failures), toneColor(StatusTone.ATTENTION));
            // Many errors say "send the file": this says to whom.
            w.statusDetail(lines, getString(R.string.ex_send_hint), pal.ink);
        } else if (view.status == ExportView.Status.READY) {
            w.statusDetail(lines, getString(R.string.ex_where), pal.sub);
        }
        content.addView(card, w.cardParams());

        // The one main button for the phase; nothing to press while the zip is written.
        LinearLayout body = w.actions();
        switch (view.primary) {
            case WRITE: body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_go), this::startExport)); break;
            case RETRY: body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_retry), this::startExport)); break;
            case SHARE:
                body.addView(w.wide(UiKit.PRIMARY, getString(R.string.ex_share), this::shareZip));
                body.addView(w.wide(UiKit.OUTLINE, getString(R.string.ex_open), () -> openFolder("Download/InfiniteLoop")));
                break;
            default: break;
        }
        boolean actionsShown = body.getChildCount() > 0;
        if (actionsShown) content.addView(body);

        String[] names = {getString(R.string.ex_client), getString(R.string.ex_server), getString(R.string.ex_install), getString(R.string.ex_app)};
        if (view.steps) {
            // The steps of a running or failed export, each with its mark (the failed one in the problem colour).
            String[] steps = {names[0], names[1], names[2], names[3], getString(R.string.ex_zip)};
            if (actionsShown) content.addView(w.divider());
            content.addView(w.section(getString(R.string.ex_steps)));
            content.addView(w.divider());
            for (int row = 0; row < steps.length; row++) {
                int state = exportPhase == 3 && row == exportStep ? UiKit.STATE_BAD
                    : row < exportStep ? UiKit.STATE_UP : row == exportStep ? UiKit.STATE_BOOT : UiKit.STATE_OFF;
                View line = phaseRow(steps[row], state);
                line.setPadding(w.dp(Widgets.EDGE_DP), 0, w.dp(Widgets.EDGE_DP), 0);
                content.addView(line);
                content.addView(w.divider());
            }
        } else if (view.status == ExportView.Status.READY) {
            // What goes into the zip, with each part's size once it is known.
            if (actionsShown) content.addView(w.divider());
            content.addView(w.section(getString(R.string.ex_contents)));
            content.addView(w.divider());
            for (int row = 0; row < names.length; row++) {
                String size = exportSizes != null && row > 0 ? LogZip.size(exportSizes[row - 1]) : "";
                content.addView(w.row(names[row], null, pal.sub, w.mono(size, 12, pal.sub), null));
                content.addView(w.divider());
            }
        }
        content.addView(w.space(24));
    }

    private void renderUninstall() {
        addSubScreenBar(getString(R.string.set_uninstall));
        TextView lead = w.paragraph(getString(R.string.un_lead), pal.sub);
        lead.setPadding(w.dp(Widgets.EDGE_DP), w.dp(8), w.dp(Widgets.EDGE_DP), w.dp(14));
        content.addView(lead);
        if (errorText != null) {
            // The same status line as the other screens' errors: a dot in the problem colour, its fix right under it.
            LinearLayout errorBox = w.column();
            errorBox.setPadding(w.dp(Widgets.EDGE_DP), 0, w.dp(Widgets.EDGE_DP), w.dp(14));
            TextView error = w.addStatusLine(errorBox, toneColor(StatusTone.BAD), errorText, pal.bad, 0);
            LinearLayout fixes = w.statusDetails();
            errorBox.addView(fixes);
            addStatusFix(fixes, error);
            content.addView(errorBox);
        }
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_stop), null, onlineServices == 0, getString(R.string.un_run), onlineServices > 0 && startDeadline == 0, this::stopServerByUser));
        content.addView(w.divider());
        content.addView(restoreModsRow());
        content.addView(w.divider());
        // Read after restoreModsRow above: while the restore is still to be done, it comes first.
        boolean restoreFirst = UninstallState.restoreFirst(shownRestore);
        content.addView(unRow(getString(R.string.un_data), getString(restoreFirst ? R.string.un_data_mods_first : R.string.un_data_hint), serverDataGone(),
            getString(unBusy == 3 ? R.string.un_deleting : R.string.un_delete), serverDataDeletable(), this::confirmDeleteServerData));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_files), "Download/InfiniteLoop", unFilesDone, getString(unBusy == 4 ? R.string.un_deleting : R.string.un_delete),
            unBusy == 0 && !modBusy, () ->
            showDialog(getString(R.string.un_files), getString(R.string.un_confirm_files), getString(R.string.un_delete), this::deleteSharedFiles, true, true)));
        content.addView(w.divider());
        content.addView(unRow(getString(R.string.un_app), getString(R.string.un_app_hint), false, getString(R.string.un_open), true, () ->
            openSafely(new Intent(Intent.ACTION_DELETE, Uri.parse("package:" + getPackageName())))));
        content.addView(w.divider());
        TextView note = w.paragraph(getString(R.string.un_note), pal.sub);
        note.setPadding(w.dp(Widgets.EDGE_DP), w.dp(16), w.dp(Widgets.EDGE_DP), w.dp(24));
        content.addView(note);
    }

    /** The server's data is gone, by Termux's last answer or the delete step, so the row reads done after a restart too. */
    private boolean serverDataGone() {
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        return UninstallState.serverDataGone(setup.getBoolean("serverDataDeleted", false), setup.getBoolean("runtimeInstalled", false));
    }

    private UninstallState.Restore restoreModsState() {
        String gamePackage = clientPackage(selectedRegion());
        SharedPreferences state = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        // Installed again since an unfinished MOD change: nothing of it is left to restore.
        boolean reinstalled = pendingFromEarlierInstall(gamePackage, state);
        UninstallState.Restore restore = UninstallState.restore(installed(gamePackage), reinstalled ? null : state.getString(gamePackage, null),
            reinstalled ? "" : state.getString(gamePackage + ".modIds", state.getString(gamePackage + ".mods", null)), !serverDataGone(),
            Boolean.TRUE.equals(shizukuRunning));
        LogDetail.changed("uninstall", "restore-mods", restore.name(), "Restore MODs on the uninstall screen: " + restore);
        return restore;
    }

    /**
     * "Restore MODs": done, or why it cannot run, from the applied MOD record, the game and the server's files. It changes
     * the game's files through Shizuku, so a Shizuku that is not ready turns the button into the step that fixes it.
     */
    private View restoreModsRow() {
        UninstallState.Restore restore = restoreModsState();
        shownRestore = restore;
        boolean idle = modWait() == ModFlow.Wait.NONE;
        String title = getString(R.string.un_mod);
        // A MOD command is awaited but Termux answered none of the last checks: opening Termux is the step to take.
        if (modTermuxSilent()) {
            return unRow(title, getString(R.string.mod_termux_silent), false, getString(R.string.fix_open_termux), true,
                this::openTermuxForModCheck);
        }
        switch (restore) {
            case DONE: return unRow(title, null, true, null, false, null);
            case NO_GAME: return unRow(title, getString(R.string.un_mod_no_game), false, getString(R.string.un_run), false, () -> { });
            case NOTHING_APPLIED: return unRow(title, getString(R.string.un_mod_nothing), false, getString(R.string.un_run), false, () -> { });
            case NO_SERVER: return unRow(title, getString(R.string.un_mod_no_server), false, getString(R.string.un_run), false, () -> { });
            case NEEDS_SHIZUKU: {
                ShizukuState shizuku = ShizukuState.of(installed(Dependencies.Kind.SHIZUKU.packageName), shizukuChecking,
                    shizukuRunning, shizukuUnauthorized);
                if (shizuku == ShizukuState.UNKNOWN && !uninstallShizukuAsked && idle) {
                    // Nobody has asked yet on this screen: ask once; "Check again" asks again on a tap.
                    uninstallShizukuAsked = true;
                    ui.post(this::checkShizuku);
                }
                switch (shizuku.next()) {
                    case OPEN_SHIZUKU:
                        return unRow(title, shizukuStatusText(shizuku), false, getString(R.string.shizuku_open), idle, this::launchShizuku);
                    case CHECK_AGAIN:
                        return unRow(title, shizukuStatusText(shizuku), false, getString(R.string.wiz_recheck), idle, this::checkShizuku);
                    case WAIT:
                        return unRow(title, shizukuStatusText(shizuku), false, getString(R.string.un_run), false, () -> { });
                    case INSTALL:
                        return unRow(title, shizukuStatusText(shizuku), false, getString(R.string.install_shizuku),
                            idle && canInstallAppUpdate(), () -> installDependency(Dependencies.Kind.SHIZUKU));
                    default:
                        return unRow(title, getString(R.string.un_mod_needs_shizuku), false, getString(R.string.un_run), false, () -> { });
                }
            }
            default:
                return unRow(title, getString(R.string.un_mod_hint), false, getString(R.string.un_run), idle,
                    () -> runTermuxMods(new ModSelection(new ArrayList<>())));
        }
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
        showDialog(title, body, positive, yes, cancellable, false);
    }

    /**
     * While the game is connected, asks once before {@code action} closes it. True when the caller must stop here: the
     * question is shown (or was already open from an earlier tap). On "Continue", {@code retry} runs the action again,
     * this time without asking; "Cancel" changes nothing.
     */
    private boolean askBeforeClosingGame(GameGuard.Action action, Runnable retry) {
        return askBeforeClosingGame(action, retry, null);
    }

    /** {@code cancelled}, if given, runs when the question is closed without "Continue". */
    private boolean askBeforeClosingGame(GameGuard.Action action, Runnable retry, Runnable cancelled) {
        boolean open = gameGuardDialog != null && gameGuardDialog.isShowing();
        GameGuard.Decision decision = gameGuard.check(GameProxyVpnService.isConnected(), open);
        if (decision == GameGuard.Decision.PROCEED) return false;
        if (decision == GameGuard.Decision.WAIT) {
            LauncherLog.event("guard", action + " waits: the close-the-game question is already open");
            return true;
        }
        LauncherLog.event("guard", action + " would close the running game: asking first");
        boolean[] confirmed = {false};
        Dialog dialog = showDialog(getString(R.string.game_close_title), getString(R.string.game_close_body),
            getString(R.string.game_close_continue), () -> {
                confirmed[0] = true;
                LauncherLog.event("guard", action + ": the user chose to close the game");
                gameGuard.runConfirmed(retry);
            }, true, true);
        dialog.setOnDismissListener(ignored -> {
            if (confirmed[0] || destroyed) return;
            LauncherLog.event("guard", action + ": not done, the game keeps running");
            if (cancelled != null) cancelled.run();
        });
        gameGuardDialog = dialog;
        return true;
    }

    /** The "Stop" buttons: stopping the server also ends a running game, so that is asked first. */
    private void stopServerByUser() {
        if (askBeforeClosingGame(GameGuard.Action.STOP_SERVER, this::stopServerByUser)) return;
        runTermuxStack(true);
    }

    /**
     * On mobile data, asks once before {@code job} downloads {@code bytes} (negative: not known beforehand). True when the
     * caller must stop here: the question is shown (or already open). On "Download", {@code retry} runs the job again and
     * this check lets it through; "Cancel" changes nothing. On Wi-Fi, or for a small download, nothing is asked.
     */
    private boolean askBeforeMeteredDownload(String job, long bytes, Runnable retry) {
        boolean metered = activeNetworkMetered();
        boolean open = meteredDialog != null && meteredDialog.isShowing();
        MeteredDownload.Decision decision = meteredDownload.check(job, bytes, metered, open, SystemClock.elapsedRealtime());
        LauncherLog.event("net", "Mobile data check for " + job + ": size " + (bytes < 0 ? "unknown" : LogDetail.bytes(bytes))
            + ", connection " + (metered ? "metered" : "unmetered or none") + ", threshold " + LogDetail.bytes(MeteredDownload.THRESHOLD)
            + " -> " + decision);
        if (decision != MeteredDownload.Decision.ASK) return decision == MeteredDownload.Decision.WAIT;
        boolean[] confirmed = {false};
        String body = bytes < 0 ? getString(R.string.metered_body_unknown)
            : getString(R.string.metered_body_size, MeteredDownload.megabytes(bytes));
        Dialog dialog = showDialog(getString(R.string.metered_title), body, getString(R.string.metered_continue), () -> {
            confirmed[0] = true;
            LauncherLog.event("net", job + ": the user chose to download on mobile data");
            meteredDownload.confirm(job, SystemClock.elapsedRealtime());
            retry.run();
        }, true, false);
        dialog.setOnDismissListener(ignored -> {
            if (!confirmed[0] && !destroyed) LauncherLog.event("net", job + ": not started, the user kept mobile data for later");
        });
        meteredDialog = dialog;
        return true;
    }

    /** Whether any network is up now (no answer counts as up: the update then fails on its own, as before). */
    private boolean networkConnected() {
        try {
            android.net.ConnectivityManager connectivity = getSystemService(android.net.ConnectivityManager.class);
            return connectivity == null || connectivity.getActiveNetwork() != null;
        } catch (RuntimeException error) {
            LauncherLog.event("net", "Network check unavailable: " + LogDetail.brief(error));
            return true;
        }
    }

    /** Whether this app's traffic goes over a metered connection now. No connection counts as unmetered: the download fails on its own. */
    private boolean activeNetworkMetered() {
        try {
            android.net.ConnectivityManager connectivity = getSystemService(android.net.ConnectivityManager.class);
            return connectivity != null && connectivity.getActiveNetwork() != null && connectivity.isActiveNetworkMetered();
        } catch (RuntimeException error) {
            LauncherLog.event("net", "Mobile data check unavailable: " + LogDetail.brief(error));
            return false;
        }
    }

    /** {@code destructive}: the confirm button deletes something and is red; any other confirm keeps the normal colour. */
    private Dialog showDialog(CharSequence title, CharSequence body, CharSequence positive, Runnable yes, boolean cancellable,
                              boolean destructive) {
        TextView message = w.paragraph(body, pal.sub);
        message.setPadding(0, w.dp(12), w.dp(8), w.dp(8));
        return showDialog(title, message, positive, () -> {
            if (yes != null) yes.run();
            return true;
        }, cancellable, destructive ? pal.bad : pal.ink);
    }

    /** The app's dialog frame around {@code body}. {@code yes} returns false to keep the dialog open. */
    private Dialog showDialog(CharSequence title, View body, CharSequence positive, java.util.function.BooleanSupplier yes,
                              boolean cancellable, int positiveColor) {
        return showDialog(title, body, positive, yes, cancellable, positiveColor, true);
    }

    private Dialog showDialog(CharSequence title, View body, CharSequence positive, java.util.function.BooleanSupplier yes,
                              boolean cancellable, int positiveColor, boolean showKeyboard) {
        Dialog dialog = new Dialog(this);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        LinearLayout box = w.column();
        box.setPadding(w.dp(24), w.dp(24), w.dp(16), w.dp(12));
        box.setBackground(UiKit.rect(pal.band, w.dp(pal.asc ? 2 : 10), pal.rule, w.dp(1)));
        TextView heading = w.text(title, 19, pal.ink);
        heading.setTypeface(UiKit.display(pal));
        heading.setAccessibilityHeading(true);
        // At a large font or in landscape the text scrolls and the buttons stay at the bottom, never off screen.
        LinearLayout scrolled = w.column();
        scrolled.addView(heading);
        scrolled.addView(body);
        ScrollView scroller = new ScrollView(this);
        scroller.setFillViewport(false);
        scroller.addView(scrolled, new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.WRAP));
        LinearLayout.LayoutParams scrollerParams = w.params(Widgets.MATCH, 0);
        scrollerParams.weight = 1;
        box.addView(scroller, scrollerParams);
        LinearLayout buttons = new LinearLayout(this) {
            @Override protected void onMeasure(int widthSpec, int heightSpec) {
                // Side by side when both labels fit on one line, otherwise one above the other (still right-aligned).
                int[] widths = new int[getChildCount()];
                int unspecified = MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED);
                for (int index = 0; index < widths.length; index++) {
                    View child = getChildAt(index);
                    child.measure(unspecified, unspecified);
                    widths[index] = child.getMeasuredWidth();
                }
                boolean stack = MeasureSpec.getMode(widthSpec) != MeasureSpec.UNSPECIFIED && ScreenRefresh.stackButtons(widths,
                    MeasureSpec.getSize(widthSpec) - getPaddingLeft() - getPaddingRight());
                setOrientation(stack ? VERTICAL : HORIZONTAL);
                super.onMeasure(widthSpec, heightSpec);
            }
        };
        buttons.setGravity(Gravity.END);
        boolean logged = !apkFlowText(title);
        String named = clip(String.valueOf(title), 60);
        if (cancellable) {
            Button cancel = w.button(UiKit.LINK, getString(R.string.cancel), () -> {
                if (logged) LauncherLog.event("ui", "dialog '" + named + "': cancel");
                dialog.dismiss();
            });
            cancel.setTextColor(pal.sub);
            cancel.setPaintFlags(cancel.getPaintFlags() & ~Paint.UNDERLINE_TEXT_FLAG);
            cancel.setMinHeight(w.dp(48));
            buttons.addView(cancel, w.params(Widgets.WRAP, Widgets.WRAP));
        }
        Button confirm = w.button(UiKit.LINK, positive, () -> {
            if (logged) LauncherLog.event("ui", "dialog '" + named + "': '" + clip(String.valueOf(positive), 40) + "'" + busyFlags());
            if (yes.getAsBoolean()) dialog.dismiss();
            else if (logged) LauncherLog.event("ui", "dialog '" + named + "' stays open: the input was refused");
        });
        confirm.setTextColor(positiveColor);
        confirm.setPaintFlags(confirm.getPaintFlags() & ~Paint.UNDERLINE_TEXT_FLAG);
        confirm.setMinHeight(w.dp(48));
        buttons.addView(confirm, w.params(Widgets.WRAP, Widgets.WRAP));
        box.addView(buttons);
        dialog.setContentView(box);
        dialog.getWindow().setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        dialog.getWindow().setSoftInputMode(showKeyboard
            ? android.view.WindowManager.LayoutParams.SOFT_INPUT_STATE_VISIBLE
            : android.view.WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_HIDDEN);
        // A result that arrives as the screen closes (back pressed, task removed) must not open a window on it: that is a
        // BadTokenException crash, or a leaked window.
        if (isFinishing() || isDestroyed()) {
            LauncherLog.event("ui", "dialog '" + named + "' not shown: the screen is closing");
            return dialog;
        }
        try {
            dialog.show();
        } catch (android.view.WindowManager.BadTokenException closed) {
            logThrowable("ui", "dialog '" + named + "' not shown: the screen's window is gone", closed);
            return dialog;
        }
        if (logged) LauncherLog.event("ui", "dialog '" + named + "' shown on " + screen);
        fitDialog(dialog);
        shownDialogs.add(new java.lang.ref.WeakReference<>(dialog));
        return dialog;
    }

    private void fitDialog(Dialog dialog) {
        int width = Math.min(getResources().getDisplayMetrics().widthPixels - w.dp(40), w.dp(360));
        dialog.getWindow().setLayout(width, Widgets.WRAP);
    }

    /**
     * Turning the phone or resizing the window keeps this activity (see configChanges in the manifest): a recreated
     * activity would close every open question and drop work that was about to report back, like a prepared APK.
     */
    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        LauncherLog.event("life", "configuration: orientation=" + (newConfig.orientation == Configuration.ORIENTATION_LANDSCAPE
                ? "landscape" : newConfig.orientation == Configuration.ORIENTATION_PORTRAIT ? "portrait" : "undefined")
            + " night=" + ((newConfig.uiMode & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES)
            + " fontScale=" + newConfig.fontScale + " locales=" + newConfig.getLocales().toLanguageTags()
            + " size=" + newConfig.screenWidthDp + "x" + newConfig.screenHeightDp + "dp smallest="
            + newConfig.smallestScreenWidthDp + "dp density=" + newConfig.densityDpi + " screen=" + screen);
        if (destroyed) return;
        shownDialogs.removeIf(reference -> {
            Dialog dialog = reference.get();
            if (dialog == null || !dialog.isShowing()) return true;
            fitDialog(dialog);
            return false;
        });
        // No render(): every screen is laid out by size, not built for one, and rebuilding it would drop what is typed in it.
        host.requestApplyInsets();
    }

    /** The home screen's main button for the current state; the same answer decides its label and what a press does. */
    private HomeAction homeAction() {
        HomeAction.State state = new HomeAction.State();
        state.playing = playStep != 0;
        state.playAfterRestart = playAfterRestart && startDeadline != 0 || playAfterMods;
        state.updating = updatePhase != Phase.IDLE;
        state.starting = startDeadline != 0;
        state.stopping = stopping;
        state.accountWork = maintenanceRequested || accountChanging || accountDeleting;
        state.modWork = modBusy;
        state.termuxInstalled = installed(TERMUX_PACKAGE);
        state.gameInstalled = clientInstalled;
        state.ready = servicesReady();
        state.partial = onlineServices > 0 && !state.ready && !remoteStopped();
        state.timedOut = lastTimedOut;
        return HomeAction.decide(state);
    }

    private void onPrimary() {
        HomeAction home = homeAction();
        switch (home.action) {
            case CANCEL_PLAY:
                if (playStep == 0 && (playAfterRestart || playAfterMods)) {
                    // The restart (or the MOD update) itself goes on; only the game it would have opened is called off.
                    LauncherLog.event("play", "Play after " + (playAfterMods ? "the MOD update" : "restart") + " cancelled by the user"
                        + busyFlags());
                    playAfterRestart = false;
                    playAfterMods = false;
                    render();
                } else {
                    playAfterRestart = false;
                    playAfterMods = false;
                    togglePlay();
                }
                break;
            case PLAY:
                LauncherLog.event("play", "Main button: " + home + " (services " + onlineServices + ", timedOut=" + lastTimedOut + ")");
                playAfterRestart = false;
                lastTimedOut = false;
                errorText = null;
                notice = null;
                if (updateServerBeforePlay()) break;
                togglePlay();
                break;
            case SET_UP:
                LauncherLog.event("play", "Main button: " + home + " (Termux is not installed)");
                runFix(ErrorHints.Fix.SETUP);
                break;
            case GET_GAME:
                openGameDownload();
                break;
            default:
                LauncherLog.event("play", "Main button ignored: " + home + busyFlags());
                break;
        }
    }

    /**
     * PLAY after the launcher updated itself: the installed server was made for the old version, so the update starts now
     * and the game opens once the server is up again (see finishRuntimeUpdate), instead of PLAY starting the old server
     * and the update waiting behind a separate button. True when PLAY went into the update.
     */
    private boolean updateServerBeforePlay() {
        // Other work that holds the server: PLAY handles it as before (it says busy) rather than an update that cannot start.
        if (updatePhase != Phase.IDLE || runtimeUpdateWaits()) return false;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        String runtime = setup.getString("runtimeVersion", "");
        String app = currentVersion();
        // The try is remembered across launcher runs: a failing update (an unpublished build, say) costs PLAY once per
        // launcher version, not once per start of the launcher.
        String tried = playUpdateTriedFor != null ? playUpdateTriedFor : setup.getString("playUpdateTriedFor", null);
        if (!ServerUpdateFlow.updateBeforePlay(customServer(), setup.getBoolean("runtimeInstalled", false), runtime, app, tried)) {
            return false;
        }
        if (!networkConnected()) {
            // Offline the update can only fail after stopping the server: play with what is installed, try next time.
            LauncherLog.event("play", "Server made for " + (runtime.isEmpty() ? "an unknown version" : runtime) + ", launcher " + app
                + ": no network, so PLAY uses the installed server and the update waits");
            return false;
        }
        playUpdateTriedFor = app;
        setup.edit().putString("playUpdateTriedFor", app).apply();
        playUpdateAskedAt = SystemClock.elapsedRealtime();
        LauncherLog.event("play", "PLAY updates the server first: installed for " + (runtime.isEmpty() ? "an unknown version" : runtime)
            + ", launcher " + app + "; the game opens once the updated server is up");
        requestRuntimeUpdate();
        render();
        return true;
    }

    /** The game is missing: the game files screen, with the official download page of the selected region opened. */
    private void openGameDownload() {
        RegionProfile region = selectedRegion();
        LauncherLog.event("client", "Get the game: opening the " + region.name + " download page from " + screen);
        errorText = null;
        if (screen != Screen.CLIENT_CHECK && screen != Screen.CLIENT_CDN) go(Screen.CLIENT_CHECK);
        openClientDistribution(region);
    }

    private void checkServices() {
        ui.removeCallbacks(probe);
        if (!visible || probing) return;
        long now = SystemClock.elapsedRealtime();
        boolean pending = getSharedPreferences("termux-operations", MODE_PRIVATE).contains(RUNTIME_STATE_ACTION);
        // Once every port answers during a start, the runtime state is the last thing to confirm: ask sooner.
        boolean confirming = startDeadline != 0 && !stopping && onlineServices == SERVICE_PORTS.length
            && !runtimeState.matches(customServer(), customAddress());
        boolean busy = startDeadline != 0 || stopping || maintenanceRequested || playStep != 0 || updatePhase != Phase.IDLE
            || accountChanging || accountDeleting || playerSyncing;
        long stateInterval = RuntimeState.stateInterval(confirming ? ACTIVE_PROBE_INTERVAL_MS : PROBE_INTERVAL_MS, busy,
            runtimeState.mode, onlineServices, SERVICE_PORTS.length, now, portsChangedAt);
        boolean steady = stateInterval >= RuntimeState.STEADY_INTERVAL_MS;
        if (steady != stateSteady) {
            stateSteady = steady;
            LauncherLog.event("probe", steady ? "Ports and runtime state settled (" + runtimeState.mode + ", " + onlineServices
                + " services): the state is asked from Termux every " + seconds(stateInterval) : "Runtime state asked at every port check again");
        }
        if (RuntimeState.probeDue(now, runtimeProbeAt, pending, stateInterval)) {
            runtimeProbeAt = now;
            queryRuntimeState();
        }
        probing = true;
        executeIfActive(executor, () -> {
            long probeStarted = SystemClock.elapsedRealtime();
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
            long probeTook = SystemClock.elapsedRealtime() - probeStarted;
            postIfActive(() -> {
                probeMillis = probeTook;
                System.arraycopy(up, 0, serviceUp, 0, up.length);
                showProgress(count, details.toString());
            });
        });
    }

    private void showProgress(int online, String details) {
        probing = false;
        boolean playAsked = playWaitingForProbe;
        playWaitingForProbe = false;
        if (!visible) return;
        lastServiceCheckAt = SystemClock.elapsedRealtime();
        ui.removeCallbacks(probe);
        ui.postDelayed(probe, startDeadline != 0 || maintenanceRequested ? ACTIVE_PROBE_INTERVAL_MS : IDLE_PROBE_INTERVAL_MS);
        if (onlineServices != online) record("Services: " + online + "/" + SERVICE_PORTS.length + " online");
        if (portsChangedAt == 0 || !details.equals(probeSeen)) portsChangedAt = lastServiceCheckAt;
        if (!details.equals(probeSeen)) {
            LauncherLog.event("probe", details + " (was " + (probeSeen == null ? "unknown" : probeSeen) + ", probe took "
                + probeMillis + " ms, runtime " + runtimeState.mode + ")");
            probeSeen = details;
        }
        heartbeat();
        int before = onlineServices;
        onlineServices = online;
        if (RuntimeState.confirmAtOnce(startDeadline != 0 && !stopping, before, online, SERVICE_PORTS.length,
                runtimeState.matches(customServer(), customAddress()),
                getSharedPreferences("termux-operations", MODE_PRIVATE).contains(RUNTIME_STATE_ACTION))) {
            LogFlow.step(serverFlow, "every port answers: asking for the runtime state now");
            runtimeProbeAt = SystemClock.elapsedRealtime();
            queryRuntimeState();
        }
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
            LauncherLog.event("timer", "Maintenance did not start within " + seconds(2 * START_TIMEOUT_MS)
                + " (runtime " + runtimeState.mode + ", " + online + " services online)");
            maintenanceFlow = LogFlow.end(maintenanceFlow, "database maintenance did not start in time");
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
            LogFlow.step(runtimeFlow, "stopping the server first (" + online + " services online)");
            updatePhase = Phase.STOPPING;
            runTermuxStack(true);
            if (startDeadline == 0) finishRuntimeUpdate(false, "Could not stop server");
            return;
        }
        if (!stopping) {
            long deadlineBefore = startDeadline;
            startDeadline = RuntimeState.startDeadline(startDeadline, SystemClock.elapsedRealtime(), startProgress, online, START_TIMEOUT_MS);
            if (startDeadline != deadlineBefore) {
                LogFlow.step(serverFlow, "progress " + startProgress + " -> " + online + " services");
                LauncherLog.event("timer", "Start made progress (" + startProgress + " -> " + online
                    + " services): deadline now " + deadline(startDeadline, SystemClock.elapsedRealtime()));
            }
            startProgress = Math.max(startProgress, online);
        }
        boolean ready = servicesReady();
        if (ready && !stopping && clearRecoveredError(ErrorHints.Recovery.SERVICES_READY)) render();
        boolean finished = startDeadline != 0 && (stopping ? runtimeState.stopComplete(stoppingRemote, serviceUp[SERVICE_PORTS.length - 1], online) : ready);
        boolean timedOut = startDeadline != 0 && !finished && SystemClock.elapsedRealtime() >= startDeadline;
        if (timedOut) {
            LauncherLog.event("timer", (stopping ? "Stop" : "Start") + " timed out after "
                + (startRequestedAt == 0 ? "an unknown time (requested by an earlier screen)" : seconds(SystemClock.elapsedRealtime() - startRequestedAt))
                + ": " + online + " services online, best " + startProgress + ", runtime " + runtimeState.mode
                + (stopping ? " stoppingRemote=" + stoppingRemote : ""));
            lastTimedOut = true;
            serverFlow = LogFlow.end(serverFlow, (stopping ? "stop" : "start") + " timed out: " + online + " services online, best "
                + startProgress + ", runtime " + runtimeState.mode);
            reportError(stopping ? "SERVER_STOP_TIMEOUT" : "SERVER_START_TIMEOUT", details);
            // A start that never became ready may still hold the ports and the runtime lock, and the next PLAY would then
            // fail with "port in use": ask it to stop now, so Try again starts from a clean state.
            if (!stopping && runSetupCommand(new String[] {"stop"}, null)) {
                stopRelayVpn();
                record("Server start timed out; stop requested");
            }
        }
        if (finished) {
            LauncherLog.event("server", (stopping ? "Stop" : "Start") + " finished after "
                + (startRequestedAt == 0 ? "an unknown time" : seconds(SystemClock.elapsedRealtime() - startRequestedAt))
                + " (runtime " + runtimeState.mode + ", " + online + " services online)");
            serverFlow = LogFlow.end(serverFlow, (stopping ? "stopped" : "started") + ": " + online + " services online, runtime "
                + runtimeState.mode);
            lastTimedOut = false;
        }
        if (finished || timedOut) startDeadline = 0;
        // The start half of a restart from the relay error ended: open the game now, or forget it if the start failed.
        boolean playNow = false;
        if (playAfterRestart && (timedOut || finished && !stopping)) {
            playAfterRestart = false;
            // Only while the user is still here and soon after their tap: a restart that finishes while they were away
            // (or long ago) must not open the game by surprise.
            boolean recent = SystemClock.elapsedRealtime() - playAfterRestartAt <= 2 * START_TIMEOUT_MS;
            playNow = finished && ready && playStep == 0 && visible && recent;
            LauncherLog.event("play", "Restart " + (timedOut ? "timed out: the game is not opened"
                : playNow ? "finished: opening the game" : "finished: the game is not opened (visible=" + visible + " recent=" + recent + ")"));
        }
        if (finished && stopping) {
            stopRelayVpn();
            if (maintenanceRequested) {
                dispatchMaintenance();
                return;
            }
            if (restartStackAfterStop) {
                restartStackAfterStop = false;
                StackRequest request = dispatchStack(false, false);
                endPlayIfNotStarted(request == StackRequest.SENT, request == StackRequest.ASKED,
                    "the server start after the stop did not reach Termux");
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
        // The probe's own refresh: the one render that keeps the screen when nothing on it changed, so TalkBack keeps its
        // place instead of the screen being rebuilt every 15 seconds.
        periodicRefresh = true;
        try {
            refreshServerButton();
        } finally {
            periodicRefresh = false;
        }
        // A server update that PLAY asked for may have left a MOD update due: the game opens once the MODs are in place.
        if (playNow && playStep == 0 && holdPlayForMods()) playNow = false;
        maybeRefreshMods();
        if (preloadWaitingForProbe) startPreparedPreloadPlay();
        else if ((playAsked || playNow) && playStep == 0) beginPlay();
        else advancePlay();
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
                // A failing list is retried with every service check: its stack is noted once per distinct failure.
                if (!String.valueOf(error).equals(accountFailureSeen)) logThrowable("accounts", "Account list could not be read", error);
                accountFailureSeen = String.valueOf(error);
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
        playerUids.clear();
        playerUids.addAll(accounts.uids);
        for (int position = 0; position < accounts.users.size(); position++) {
            playerLabels.add(PlayerAccounts.label(accounts, position,
                getString(R.string.account_label), getString(R.string.account_label_last)));
        }
        playerCurrent = accounts.current;
        clearRecoveredError(ErrorHints.Recovery.ACCOUNTS_LISTED);
        render();
    }

    private void selectPlayer(String username) {
        selectPlayer(username, false);
    }

    private void selectPlayer(String username, boolean newlyCreated) {
        String password = runtimeState.databasePassword;
        if (accountChanging || playerSyncing || password == null || runtimeState.mode != RuntimeState.Mode.LOCAL) {
            LauncherLog.event("accounts", "Account switch not started: runtime " + runtimeState.mode + ", database "
                + (password == null ? "closed" : "open") + (newlyCreated ? " (new account)" : "") + busyFlags());
            if (newlyCreated) {
                // The account exists: say so and where to pick it, instead of nothing at all.
                notice = getString(R.string.account_created_select);
                render();
            }
            return;
        }
        accountChanging = true;
        render();
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            try {
                PlayerAccounts.select(username, password);
                postIfActive(() -> {
                    accountChanging = false;
                    playerCurrent = username;
                    // "Account created, select it" is done once an account is selected.
                    if (getString(R.string.account_created_select).equals(notice)) notice = null;
                    record("Account selected");
                    syncPlayers();
                });
            } catch (IOException error) {
                logThrowable("accounts", "Account could not be selected (new=" + newlyCreated + ")", error);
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

    private void showEditAccountDialog(long uid, String oldLoginId) {
        if (!LauncherDebug.isEnabled(this)) return;
        LinearLayout fields = w.column();
        EditText loginId = accountField(getString(R.string.account_login_id));
        loginId.setText(oldLoginId);
        // The login ID is filled in, so its hint is gone: a visible label says what each field is, also to TalkBack.
        fields.addView(fieldLabel(getString(R.string.account_login_id), loginId));
        fields.addView(loginId);
        EditText password = accountField(getString(R.string.account_new_password));
        password.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        password.setSaveEnabled(false);
        fields.addView(fieldLabel(getString(R.string.account_new_password), password));
        fields.addView(password);
        showDialog(getString(R.string.account_edit), fields, getString(R.string.account_save), () -> {
            String name = loginId.getText().toString().trim();
            if (!PlayerAccounts.validLoginId(name)) {
                loginId.setError(getString(R.string.account_invalid_name));
                return false;
            }
            char[] secret = new char[password.length()];
            password.getText().getChars(0, password.length(), secret, 0);
            if (!PlayerAccounts.validLoginPassword(secret)) {
                java.util.Arrays.fill(secret, '\0');
                password.setError(getString(R.string.account_password_invalid));
                return false;
            }
            if (!editAccountCredentials(uid, oldLoginId, name, secret)) {
                java.util.Arrays.fill(secret, '\0');
                return false;
            }
            password.getText().clear();
            return true;
        }, true, pal.ink);
    }

    private boolean editAccountCredentials(long uid, String oldLoginId, String loginId, char[] secret) {
        if (!LauncherDebug.isEnabled(this)) return false;
        String databasePassword = runtimeState.databasePassword;
        if (accountChanging || playerSyncing || maintenanceRequested ||
                runtimeState.mode != RuntimeState.Mode.LOCAL || databasePassword == null) return false;
        accountChanging = true;
        accountFlow = LogFlow.restart(accountFlow, "account-edit", "login id " + loginId.length() + " chars"
            + (loginId.equals(oldLoginId) ? ", unchanged" : ", changed") + ", new password " + secret.length + " chars");
        render();
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            int message = R.string.account_edit_saved;
            try {
                PlayerAccounts.editCredentials(databasePassword, uid, oldLoginId, loginId, secret);
            } catch (PlayerAccounts.Refused error) {
                LauncherLog.event("accounts", "Account edit refused: reason " + error.reason);
                message = error.reason == PlayerAccounts.Refused.NAME_IN_USE
                    ? R.string.account_name_taken : R.string.account_edit_failed;
            } catch (IOException error) {
                logThrowable("accounts", "Account edit failed", error);
                message = R.string.account_edit_failed;
            } finally {
                java.util.Arrays.fill(secret, '\0');
            }
            int result = message;
            accountFlow = LogFlow.end(accountFlow, result == R.string.account_edit_saved ? "saved"
                : result == R.string.account_name_taken ? "refused: the login id is in use" : "failed");
            postIfActive(() -> {
                accountChanging = false;
                Toast.makeText(this, result, Toast.LENGTH_LONG).show();
                syncPlayers();
            });
        });
        return true;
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

    /** A visible name above {@code field}, tied to it so TalkBack reads it with the field. */
    private TextView fieldLabel(CharSequence name, EditText field) {
        if (field.getId() == View.NO_ID) field.setId(View.generateViewId());
        TextView label = w.text(name, 13, pal.sub);
        label.setPadding(0, w.dp(14), 0, 0);
        label.setLabelFor(field.getId());
        if (field.getLayoutParams() instanceof LinearLayout.LayoutParams) {
            ((LinearLayout.LayoutParams) field.getLayoutParams()).topMargin = w.dp(2);
        }
        return label;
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
        accountFlow = LogFlow.restart(accountFlow, "account-create", "name " + username.length() + " chars");
        accountChanging = runSetupCommand(new String[] {"account-create", username}, result);
        if (accountChanging) {
            LogFlow.step(accountFlow, "sent to Termux; waiting up to " + seconds(ACCOUNT_CREATE_TIMEOUT_MS));
            armTimer("accountCreate");
            ui.postAtTime(accountCreateTimeout, SystemClock.uptimeMillis() + ACCOUNT_CREATE_TIMEOUT_MS);
        } else {
            accountFlow = LogFlow.end(accountFlow, "not sent to Termux");
            finishAccountCreate();
            // Nothing reached the database: the fix is Termux's, not the server's.
            reportError(termuxSendFailureCode(), "Could not request account creation from Termux: " + termuxRefusal());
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
        LauncherLog.event("accounts", "Account creation still awaited from an earlier screen: "
            + seconds(Math.max(0, expires - SystemClock.elapsedRealtime())) + " left");
        accountChanging = true;
        ui.postDelayed(accountCreateTimeout, Math.min(ACCOUNT_CREATE_TIMEOUT_MS,
            Math.max(0, expires - SystemClock.elapsedRealtime())));
    }

    /** Starts the wait for a busy flag set just before: its deadline is kept in preferences, so a new screen keeps it. */
    private void armBusyDeadline(String key, long timeout) {
        getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit().putLong(key, SystemClock.elapsedRealtime() + timeout).apply();
        checkBusyDeadlines();
    }

    private void clearBusyDeadline(String key) {
        getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit().remove(key).remove(key + BUSY_LIVENESS)
            .remove(key + ClientFilesJob.JOB).remove(key + ClientFilesJob.REGION).remove(key + ClientFilesJob.OPERATION).apply();
    }

    /**
     * A MOD command, game-files job or uninstall step still awaited when the process was gone (no saved screen): busy
     * again until its answer or its deadline, so that a second command cannot start over the first.
     */
    private void restoreBusyOperations() {
        SharedPreferences deadlines = getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE);
        SharedPreferences operations = getSharedPreferences("termux-operations", MODE_PRIVATE);
        long now = SystemClock.elapsedRealtime();
        long mod = deadlines.getLong(BUSY_MOD, 0);
        BusyDeadline.State modState = BusyDeadline.state(true, mod, now, BusyDeadline.MOD_MS);
        // Overdue too: busy again for a moment, so that checkBusyDeadlines below says it got no answer and offers
        // "Try again", instead of a silent button over a pending MOD state.
        if (!modBusy && operations.contains(MOD_RESULT_ACTION)
                && (modState == BusyDeadline.State.WAITING || modState == BusyDeadline.State.EXPIRED)) {
            modBusy = true;
            modRestoring = deadlines.getBoolean(BUSY_MOD + ".restoring", false);
            modAuto = deadlines.getBoolean(BUSY_MOD + ".auto", false);
            modLabelRes = modRestoring ? R.string.restoring : modAuto ? R.string.mods_updating : R.string.building;
            LauncherLog.event("mod", "MOD " + (modRestoring ? "restore" : "apply") + " still awaited from an earlier screen: "
                + (modState == BusyDeadline.State.EXPIRED ? "overdue" : seconds(mod - now) + " left"));
        }
        long uninstall = deadlines.getLong(BUSY_UNINSTALL, 0);
        int step = deadlines.getInt(BUSY_UNINSTALL + ".step", 0);
        if (unBusy == 0 && (step == 3 || step == 4) && operations.contains(UNINSTALL_ACTION)
                && BusyDeadline.state(true, uninstall, now, BusyDeadline.UNINSTALL_MS) == BusyDeadline.State.WAITING) {
            unBusy = step;
            LauncherLog.event("uninstall", "Uninstall step " + step + " still awaited from an earlier screen: "
                + seconds(uninstall - now) + " left");
        }
        long files = deadlines.getLong(BUSY_CLIENT_FILES, 0);
        ClientFilesJob job = ClientFilesJob.restore(clientCdnApplying != null, operations.contains(CLIENT_CDN_APPLY_RESULT),
            deadlines.getString(BUSY_CLIENT_FILES + ClientFilesJob.JOB, null),
            deadlines.getString(BUSY_CLIENT_FILES + ClientFilesJob.REGION, null),
            deadlines.getString(BUSY_CLIENT_FILES + ClientFilesJob.OPERATION, null), files, now);
        if (job != null) {
            clientCdnApplying = job.region;
            clientCdnOperation = job.operation;
            clientCdnJob = job.job;
            clientCdnProgress = null;
            clientCdnProgressRequested = 0;
            clientFilesLastCheck = false;
            LauncherLog.event("client", "Client files " + (job.operation == null ? "update" : job.operation) + " for " + job.region
                + " still awaited from an earlier screen: " + seconds(files - now) + " left");
            scheduleClientCdnProgress();
        }
        checkBusyDeadlines();
    }

    /**
     * Frees a button held busy by a Termux command whose answer is overdue: a Termux that was killed or force-stopped
     * never sends it. The user then gets the button back ("Try again") and Export Logs, instead of a button that stays
     * disabled for good. Runs only while the screen shows: a result stored meanwhile is delivered first in onStart.
     */
    private void checkBusyDeadlines() {
        ui.removeCallbacks(busyDeadlineCheck);
        if (destroyed || !visible) return;
        SharedPreferences deadlines = getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE);
        long now = SystemClock.elapsedRealtime();
        switch (BusyDeadline.state(modBusy, deadlines.getLong(BUSY_MOD, 0), now, BusyDeadline.MOD_MS)) {
            case IDLE: if (deadlines.contains(BUSY_MOD)) clearBusyDeadline(BUSY_MOD); break;
            case UNARMED: deadlines.edit().putLong(BUSY_MOD, now + BusyDeadline.MOD_MS).apply(); break;
            case EXPIRED: expireModCommand(); break;
            default: break;
        }
        switch (BusyDeadline.state(clientCdnApplying != null, deadlines.getLong(BUSY_CLIENT_FILES, 0), now, BusyDeadline.CLIENT_FILES_MS)) {
            case IDLE: if (deadlines.contains(BUSY_CLIENT_FILES)) clearBusyDeadline(BUSY_CLIENT_FILES); break;
            case UNARMED: deadlines.edit().putLong(BUSY_CLIENT_FILES, now + BusyDeadline.CLIENT_FILES_MS).apply(); break;
            case EXPIRED: expireClientFiles(now); break;
            default: break;
        }
        switch (BusyDeadline.state(unBusy != 0, deadlines.getLong(BUSY_UNINSTALL, 0), now, BusyDeadline.UNINSTALL_MS)) {
            case IDLE: if (deadlines.contains(BUSY_UNINSTALL)) clearBusyDeadline(BUSY_UNINSTALL); break;
            case UNARMED: deadlines.edit().putLong(BUSY_UNINSTALL, now + BusyDeadline.UNINSTALL_MS).apply(); break;
            case EXPIRED: expireUninstallStep(); break;
            default: break;
        }
        long next = BusyDeadline.untilNext(now, deadlines.getLong(BUSY_MOD, 0), deadlines.getLong(BUSY_CLIENT_FILES, 0),
            deadlines.getLong(BUSY_UNINSTALL, 0));
        if (next >= 0) ui.postDelayed(busyDeadlineCheck, Math.min(next, BusyDeadline.MOD_MS) + 1_000);
        checkModLiveness();
    }

    private void expireModCommand() {
        boolean restoring = modRestoring;
        LauncherLog.event("timer", "MOD " + (restoring ? "restore" : "apply") + " got no answer from Termux before its deadline; "
            + "the button is free again (the MOD state stays pending)");
        modBusy = false;
        modAuto = false;
        dropPlayAfterMods("the MOD command got no answer");
        clearBusyDeadline(BUSY_MOD);
        TermuxResultReceiver.clear(this, MOD_RESULT_ACTION);
        TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
        modLabelRes = restoring ? R.string.apply_mods : R.string.ex_retry;
        reportError("TERMUX_NO_ANSWER", "MOD " + (restoring ? "restore" : "apply") + " result timed out");
    }

    /**
     * Asks Termux, while the screen shows and a MOD command's answer is awaited, whether that command still runs
     * ({@link ModLiveness}): a Termux that was force-stopped or killed under it never sends its answer, and the button would
     * read "Building…" until the deadline. Two "over" answers in a row end the wait as interrupted; questions that get no
     * answer only add the "Termux may be closed" line. Runs again by itself until the command's answer or that end.
     */
    private void checkModLiveness() {
        ui.removeCallbacks(modLivenessCheck);
        if (destroyed || !visible || !modBusy) return;
        SharedPreferences deadlines = getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE);
        long expires = deadlines.getLong(BUSY_MOD, 0);
        if (expires <= 0) return;
        long now = SystemClock.elapsedRealtime();
        long sentAt = expires - BusyDeadline.MOD_MS;
        ModLiveness live = ModLiveness.restore(deadlines.getString(BUSY_MOD + BUSY_LIVENESS, null), now);
        boolean outstanding = getSharedPreferences("termux-operations", MODE_PRIVATE).contains(MOD_ALIVE_ACTION);
        if (live.probeOverdue(now, outstanding)) {
            boolean wasSilent = live.termuxSilent();
            live = live.unanswered();
            outstanding = false;
            TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
            deadlines.edit().putString(BUSY_MOD + BUSY_LIVENESS, live.save()).apply();
            LauncherLog.event("mod", "MOD check (setup.sh mod-alive) got no answer from Termux in " + seconds(now - live.lastProbeAt)
                + " -> " + live + (live.termuxSilent() ? "; the screen says Termux may be closed and offers to open it" : "")
                + " (the MOD command is still awaited)");
            if (live.termuxSilent() != wasSilent) render();
        }
        if (live.probeDue(sentAt, now, outstanding)) {
            live = sendModAliveProbe(live, now);
            outstanding = getSharedPreferences("termux-operations", MODE_PRIVATE).contains(MOD_ALIVE_ACTION);
        }
        ui.postDelayed(modLivenessCheck, Math.max(1_000, live.nextCheckAt(sentAt, outstanding) - now + 500));
    }

    /** Sends `setup.sh mod-alive` to Termux for the awaited MOD command; returns the state with the question noted. */
    private ModLiveness sendModAliveProbe(ModLiveness live, long now) {
        String channel = getSharedPreferences("termux-operations", MODE_PRIVATE).getString(MOD_RESULT_ACTION, null);
        ModLiveness asked = live.probeSent(now);
        SharedPreferences deadlines = getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE);
        if (channel == null) {
            // No answer channel: the next onStart frees the button (nothing could deliver an answer); do not ask about it.
            LauncherLog.event("mod", "MOD check not sent: no MOD answer is awaited any more");
            deadlines.edit().putString(BUSY_MOD + BUSY_LIVENESS, asked.save()).apply();
            return asked;
        }
        if (!installed(TERMUX_PACKAGE) || packageDisabled(TERMUX_PACKAGE)
                || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            // Nothing can ask Termux: as good as a question it did not answer (only the hint; the wait goes on).
            asked = asked.unanswered();
            deadlines.edit().putString(BUSY_MOD + BUSY_LIVENESS, asked.save()).apply();
            LauncherLog.event("mod", "MOD check could not be sent (Termux missing, disabled or not allowed) -> " + asked);
            render();
            return asked;
        }
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", new String[] {SETUP_PATH, "mod-alive"});
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop MOD check");
        // The MOD command it asks about: an answer that comes after that command answered, or after another one was sent,
        // is about a run nobody waits for.
        Intent result = new Intent(MOD_ALIVE_ACTION).putExtra("modChannel", channel);
        command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
        String[] arguments = command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS");
        try {
            if (startForegroundService(command) == null) {
                logDispatch(MOD_ALIVE_ACTION, arguments, false, "startForegroundService returned null");
                TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
                asked = asked.unanswered();
            } else {
                logDispatch(MOD_ALIVE_ACTION, arguments, true, null);
            }
        } catch (RuntimeException notSent) {
            logThrowable("termux", "MOD check not sent", notSent);
            TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
            asked = asked.unanswered();
        }
        deadlines.edit().putString(BUSY_MOD + BUSY_LIVENESS, asked.save()).apply();
        LauncherLog.event("mod", "MOD check (setup.sh mod-alive) asked " + seconds(now - (deadlines.getLong(BUSY_MOD, 0) - BusyDeadline.MOD_MS))
            + " after the MOD " + (modRestoring ? "restore" : "apply") + " was sent -> " + asked);
        if (asked.termuxSilent() != live.termuxSilent()) render();
        return asked;
    }

    /** The answer to a MOD check: counts it, and ends the wait as interrupted after two "over" answers in a row. */
    private void handleModAlive(Intent intent) {
        intent.setAction(null);
        Bundle result = intent.getBundleExtra("result");
        intent.removeExtra("result");
        String channel = intent.getStringExtra("modChannel");
        String awaited = getSharedPreferences("termux-operations", MODE_PRIVATE).getString(MOD_RESULT_ACTION, null);
        if (!modBusy || channel == null || !channel.equals(awaited)) {
            ignoredResult(MOD_ALIVE_ACTION, !modBusy ? "no MOD command is awaited any more (its own answer came first)"
                : "it is about another MOD command");
            return;
        }
        boolean succeeded = result != null && result.getInt("exitCode", -1) == 0
            && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
        ModLiveness.Answer answer = ModLiveness.parse(succeeded, result == null ? null : result.getString("stdout", ""));
        SharedPreferences deadlines = getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE);
        long now = SystemClock.elapsedRealtime();
        ModLiveness before = ModLiveness.restore(deadlines.getString(BUSY_MOD + BUSY_LIVENESS, null), now);
        ModLiveness live = before.answered(answer.run);
        int oldPhase = modProgressPhase;
        if (answer.run == ModLiveness.Run.RUNNING && answer.phase != null) {
            int phase = ErrorHints.modPhase(answer.phase);
            if (phase != 0) modProgressPhase = phase;
        }
        deadlines.edit().putString(BUSY_MOD + BUSY_LIVENESS, live.save()).apply();
        LauncherLog.event("mod", "MOD check answered " + answer.describe() + (before.lastProbeAt == 0 ? ""
            : " in " + (now - before.lastProbeAt) + " ms") + " -> " + live
            + (live.interrupted() ? "" : answer.run == ModLiveness.Run.ENDED ? "; asking once more before giving up on the answer"
                : "; still waiting for the MOD command's answer"));
        if (live.interrupted()) {
            endModInterrupted(answer.describe());
            return;
        }
        if (before.termuxSilent() != live.termuxSilent() || oldPhase != modProgressPhase) render();
        checkModLiveness();
    }

    /**
     * The awaited MOD command is over and its answer will never come (Termux was closed under it). The button is free with
     * "Try again"; the MOD state stays pending, so PLAY still asks to apply or restore. The MOD answer channel stays open:
     * a real answer that still comes (a run that ended just then) is handled as usual and decides over this.
     */
    private void endModInterrupted(String why) {
        boolean restoring = modRestoring;
        LauncherLog.event("mod", "MOD " + (restoring ? "restore" : "apply") + " was interrupted: Termux says the run is over ("
            + why + ") and no answer came; the button offers to try again (the MOD state stays pending; a late answer still counts)");
        modBusy = false;
        modAuto = false;
        dropPlayAfterMods("the MOD command was interrupted");
        clearBusyDeadline(BUSY_MOD);
        TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
        ui.removeCallbacks(modLivenessCheck);
        modLabelRes = restoring ? R.string.apply_mods : R.string.ex_retry;
        reportError("MOD_INTERRUPTED", "MOD " + (restoring ? "restore" : "apply") + " interrupted: " + why);
    }

    /** Termux ran none of the last MOD checks while the MOD command is awaited: the screen offers to open it. */
    private boolean modTermuxSilent() {
        if (!modBusy) return false;
        return ModLiveness.restore(getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).getString(BUSY_MOD + BUSY_LIVENESS, null),
            SystemClock.elapsedRealtime()).termuxSilent();
    }

    /** Opens Termux from the "Termux may be closed" line; the next MOD check is asked when the screen shows again. */
    private void openTermuxForModCheck() {
        LauncherLog.event("mod", "Termux opened from the MOD screen: it answered none of the last MOD checks");
        runFix(ErrorHints.Fix.OPEN_TERMUX);
    }

    private void expireClientFiles(long now) {
        String region = clientCdnApplying;
        String operation = clientCdnOperation;
        String kind = operation == null ? "update" : operation;
        if (!clientFilesLastCheck && clientCdnJob != null) {
            // Its screen may have been closed, so nothing asked for progress: ask once more before giving up.
            clientFilesLastCheck = true;
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit()
                .putLong(BUSY_CLIENT_FILES, now + BusyDeadline.CLIENT_FILES_LAST_CHECK_MS).apply();
            LauncherLog.event("timer", "Client files " + kind + ": no progress before the deadline; one last progress check");
            askClientCdnProgress(now);
            return;
        }
        LauncherLog.event("timer", "Client files " + kind + " for " + region + " got no answer from Termux before its deadline; "
            + "the button is free again");
        clientCdnJob = null;
        clientCdnProgress = null;
        ui.removeCallbacks(clientCdnProgressPoll);
        TermuxResultReceiver.clear(this, CLIENT_CDN_PROGRESS_RESULT);
        TermuxResultReceiver.clear(this, CLIENT_CDN_APPLY_RESULT);
        clientCdnApplying = null;
        clientCdnOperation = null;
        clientFilesLastCheck = false;
        clearBusyDeadline(BUSY_CLIENT_FILES);
        if (region != null) setClientNotice(region, getString(R.string.err_termux_no_answer), true, operation != null);
    }

    private void expireUninstallStep() {
        int step = unBusy;
        LauncherLog.event("timer", "Uninstall step " + step + " got no answer from Termux before its deadline; the buttons are free again");
        unBusy = 0;
        clearBusyDeadline(BUSY_UNINSTALL);
        TermuxResultReceiver.clear(this, UNINSTALL_ACTION);
        reportError("TERMUX_NO_ANSWER", "Uninstall step " + step + " result timed out");
    }

    private void confirmDeleteAccount(String username, String label) {
        showDialog(getString(R.string.account_delete_title), getString(R.string.account_delete_body, label),
            getString(R.string.un_delete), () -> deleteAccount(username), true, true);
    }

    private boolean accountMaintenanceAttempted;

    /** Whether an account may be deleted now; while the game is connected, deleting would stop its server. */
    private AccountGuard.Delete accountDeletion() {
        return AccountGuard.delete(runtimeStatusInstalled, accountChanging || accountDeleting || maintenanceRequested,
            GameProxyVpnService.isConnected(), playStep != 0);
    }

    private void deleteAccount(String username) {
        // The dialog may have stayed open while the game was started: check again before anything is stopped.
        if (accountDeletion() == AccountGuard.Delete.IN_GAME) {
            LauncherLog.event("accounts", "Deletion refused: the game is connected (play step " + playStep + ")");
            errorText = getString(R.string.account_delete_in_game);
            render();
            return;
        }
        if (requestMaintenance(username)) return;
        // The row could be swiped while something else ran; say why nothing happened and what to do.
        errorText = getString(R.string.account_delete_busy);
        render();
    }

    private boolean requestMaintenance(String username) {
        if (accountChanging || playerSyncing || maintenanceRequested || startDeadline != 0 || updatePhase != Phase.IDLE
            || !runtimeStatusInstalled || onlineServices < 0) {
            LauncherLog.event("accounts", "Maintenance not started (" + (username == null ? "listing" : "deletion")
                + "): playerSyncing=" + playerSyncing + " runtimeInstalled=" + runtimeStatusInstalled
                + " services=" + onlineServices + busyFlags());
            return false;
        }
        LauncherLog.event("accounts", "Maintenance requested for " + (username == null ? "listing accounts" : "a deletion")
            + " with " + onlineServices + " services online");
        maintenanceFlow = LogFlow.restart(maintenanceFlow, username == null ? "account-maintenance" : "account-delete",
            onlineServices + " services online");
        maintenanceDelete = username;
        maintenanceRequested = true;
        accountMaintenanceAttempted = true;
        maintenanceDeadline = SystemClock.elapsedRealtime() + 2 * START_TIMEOUT_MS;
        if (onlineServices == 0) dispatchMaintenance();
        else dispatchStack(true, false);
        return true;
    }

    private void dispatchMaintenance() {
        if (!runSetupCommand(new String[] {"maintenance"}, null)) {
            maintenanceFlow = LogFlow.end(maintenanceFlow, "maintenance command not sent");
            maintenanceRequested = false;
            reportError(termuxSendFailureCode(), "Could not start database maintenance: " + termuxRefusal());
        } else {
            LogFlow.step(maintenanceFlow, "maintenance command sent");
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
        maintenanceDeleting = username != null;
        if (maintenanceFlow == null) maintenanceFlow = LogFlow.start(automaticRecovery ? "account-recovery" : "account-delete",
            "maintenance mode reached without a flow of this screen");
        LogFlow.step(maintenanceFlow, "database open in maintenance mode: " + (username == null ? "listing" : "deleting, then listing"));
        if (automaticRecovery && startDeadline != 0) startDeadline = SystemClock.elapsedRealtime() + 900_000L;
        executeIfActive(ACCOUNT_EXECUTOR, () -> {
            PlayerAccounts.Listing listing = null;
            Exception failure = null;
            try {
                if (username != null) PlayerAccounts.delete(username, password);
                listing = PlayerAccounts.list(password, true);
            } catch (IOException | RuntimeException error) {
                failure = error;
                logThrowable("accounts", automaticRecovery ? "Account recovery failed" : "Account deletion failed", error);
            }
            PlayerAccounts.Listing shown = listing;
            Exception problem = failure;
            // The stop request must reach Termux even if the activity was replaced.
            runSetupCommand(new String[] {automaticRecovery && problem == null ? "account-recovered" : "stop"}, null);
            maintenanceFlow = LogFlow.end(maintenanceFlow, problem == null ? (username == null ? "accounts listed" : "deleted")
                : (problem instanceof PlayerAccounts.Refused ? "refused: reason " + ((PlayerAccounts.Refused) problem).reason
                : "failed: " + problem.getClass().getName()));
            postIfActive(() -> {
                runtimeState = RuntimeState.read("");
                accountDeleting = accountChanging = false;
                maintenanceDeleting = false;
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
            LauncherLog.event("timer", "Relay did not connect within 30 s (relayRetried=" + relayRetried + ", vpn up="
                + GameProxyVpnService.isConnected() + ")");
        }
        // Another VPN taking over or the VPN consent being gone are the user's choices: never undone behind their back.
        if (failure != null && playStep == 2 && !relayRetried
                && !failure.contains("RELAY_REVOKED") && !failure.contains("RELAY_ESTABLISH")) {
            // One quiet retry first: a relay that failed to come up usually starts on a second try, and asking the user to
            // stop and start the server for it is the one thing they should not have to work out.
            relayRetried = true;
            record("Relay failed (" + failure + "), retrying once");
            vpnStartDeadline = 0;
            stopRelayVpn();
            ui.postDelayed(() -> { if (playStep == 2 && !destroyed) startRelayVpn(); }, 1_000);
            failure = null;
        }
        if (failure != null) {
            vpnStartDeadline = 0;
            relayRetried = false;
            LogFlow.step(playFlow, "relay VPN failed: " + LogDetail.withoutAddresses(failure));
            playStep = RuntimeState.playStepAfterVpnFailure(playStep);
            reportError("RELAY", failure);
            refreshWizard();
        }
        boolean connected = GameProxyVpnService.isConnected();
        if (connected) relayRetried = false;
        if (vpnConnected != connected) {
            record(connected ? "Relay connected" : "Relay stopped");
            LogFlow.step(playFlow, connected ? "relay VPN connected" : "relay VPN stopped");
        }
        vpnConnected = connected;
        advancePlay();
        trackState();
        // One chain only, however often this runs; fast only while PLAY or a relay start waits for the relay.
        ui.removeCallbacks(updateVpnButton);
        if (visible) ui.postDelayed(updateVpnButton, PollPlan.vpnRefreshMs(playStep, vpnStartDeadline));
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

    /**
     * Starts the polls onStop paused, for work still under way: the server update's progress (its first run checks the
     * deadline and asks Termux at once) and the game files' progress.
     */
    private void resumeProgressPolls() {
        if (updatePhase == Phase.INSTALLING && !ui.hasCallbacks(updateProgressPoll)) {
            LauncherLog.event("update", "Server update still under way: progress polls resumed");
            ui.post(updateProgressPoll);
        }
        scheduleClientCdnProgress();
    }

    /**
     * Watches for a game being installed, updated, enabled or removed while the launcher shows: the cached list of
     * installed games is dropped and the screen built again. Termux's install moves the setup wizard on at once. Other
     * apps' changes are ignored.
     */
    private void registerClientWatch() {
        if (clientWatch != null) return;
        clientWatch = new android.content.BroadcastReceiver() {
            @Override public void onReceive(Context context, Intent intent) {
                String name = intent.getData() == null ? null : intent.getData().getSchemeSpecificPart();
                if (destroyed) return;
                if (TERMUX_PACKAGE.equals(name)) {
                    // Termux just installed (or removed): the wizard moves on now, not at the next 15-second probe, so
                    // a stale "Install Termux" is never there to download it a second time.
                    LauncherLog.event("wizard", "Termux package: " + intent.getAction() + "; setup step looked up again");
                    if (!visible) return;
                    refreshWizard();
                    askTermuxPermissionIfJustInstalled("Termux installed");
                    return;
                }
                if (!ClientPackages.isClient(name)) return;
                LauncherLog.event("client", "Game package " + name + ": " + intent.getAction() + "; installed games looked up again");
                installedClientsCache = null;
                if (visible) refreshWizard();
            }
        };
        android.content.IntentFilter filter = new android.content.IntentFilter();
        filter.addAction(Intent.ACTION_PACKAGE_ADDED);
        filter.addAction(Intent.ACTION_PACKAGE_REMOVED);
        filter.addAction(Intent.ACTION_PACKAGE_REPLACED);
        filter.addAction(Intent.ACTION_PACKAGE_CHANGED);
        filter.addDataScheme("package");
        try {
            if (android.os.Build.VERSION.SDK_INT >= 33) registerReceiver(clientWatch, filter, Context.RECEIVER_NOT_EXPORTED);
            else registerReceiver(clientWatch, filter);
        } catch (RuntimeException error) {
            // Without the watch every look asks Android again, as before the cache.
            clientWatch = null;
            logThrowable("client", "Game package watch not registered; installed games are looked up each time", error);
        }
    }

    private void unregisterClientWatch() {
        if (clientWatch == null) return;
        try {
            unregisterReceiver(clientWatch);
        } catch (RuntimeException ignored) {
            // Already gone with the screen.
        }
        clientWatch = null;
        installedClientsCache = null;
    }

    /**
     * The installed games, looked up once while the screen shows (a launcher-app query and one package lookup per known
     * build, on the UI thread) and then kept until a game package changes (see registerClientWatch). A copy each time.
     */
    private List<String> installedClients() {
        List<String> cached = installedClientsCache;
        if (cached != null && clientWatch != null) return new ArrayList<>(cached);
        List<String> found = lookUpInstalledClients();
        installedClientsCache = clientWatch == null ? null : java.util.Collections.unmodifiableList(new ArrayList<>(found));
        return found;
    }

    private List<String> lookUpInstalledClients() {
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
        readAvailableUpdate();
        render();
    }

    private void readAvailableUpdate() {
        String tag = getSharedPreferences("app-update", MODE_PRIVATE).getString("availableTag", null);
        String version = UpdateChecker.versionOfTag(tag);
        boolean newer = version != null && UpdateChecker.compare(version, currentVersion()) > 0;
        availableTag = newer ? tag : null;
    }

    private void checkUpdates(boolean manual) {
        if (updateChecking) return;
        SharedPreferences preferences = getSharedPreferences("app-update", MODE_PRIVATE);
        long now = SystemClock.elapsedRealtime();
        long lastSuccess = preferences.getLong("lastAppCheck", preferences.getLong("lastSuccess", 0));
        long age = System.currentTimeMillis() - lastSuccess;
        boolean recentlyChecked = lastUpdateCheckAt != 0 && now - lastUpdateCheckAt < UPDATE_CHECK_INTERVAL_MS;
        boolean fresh = lastSuccess > 0 && age >= 0 && age < UPDATE_CHECK_INTERVAL_MS;
        boolean checkApp = manual || (!recentlyChecked && !fresh);
        // Coming back from a dialog, a picker, Termux or the game is not a reason to ask GitHub again within minutes.
        boolean checkServer = PollPlan.serverCheckDue(manual, now, lastServerCheckAt);
        if (!checkApp && !checkServer) {
            LauncherLog.event("update", "Update check skipped: the release list was "
                + (recentlyChecked ? "asked " + seconds(now - lastUpdateCheckAt) + " ago by this screen" : "read " + seconds(age) + " ago")
                + ", the server build " + seconds(now - lastServerCheckAt) + " ago");
            return;
        }
        if (checkApp) lastUpdateCheckAt = now;
        boolean previousAppFailure = appCheckFailed;
        updateChecking = true;
        render();
        String repository = updateRepository();
        String current = currentVersion();
        boolean includePrereleases = preferences.getBoolean("includePrereleases", false);
        executeIfActive(updateExecutor, () -> {
            // The server manifest and the release list are independent requests: fetch them side by side.
            FutureTask<UpdateChecker.ServerBuild> serverCheck = new FutureTask<>(() -> AppUpdater.checkServer(repository));
            if (checkServer && checkApp) new Thread(serverCheck, "server-update-check").start();
            else if (checkServer) serverCheck.run();
            boolean appFailed = previousAppFailure;
            if (checkApp) {
                try {
                    String tag = AppUpdater.check(repository, current, includePrereleases);
                    preferences.edit().putString("availableTag", tag).putLong("lastAppCheck", System.currentTimeMillis()).apply();
                    appFailed = false;
                } catch (Exception error) {
                    appFailed = true;
                    record("Update check failed: " + error.getClass().getSimpleName());
                    logThrowable("update", "App update check failed", error);
                }
            }
            boolean serverFailed = false;
            boolean serverAnswered = false;
            if (checkServer) {
                try {
                    cacheServerBuild(serverCheck.get());
                    serverAnswered = true;
                } catch (InterruptedException error) {
                    Thread.currentThread().interrupt();
                    serverCheck.cancel(true);
                    serverFailed = true;
                    record("Server update check failed: " + error.getClass().getSimpleName());
                } catch (Exception error) {
                    Throwable cause = error instanceof ExecutionException && error.getCause() != null ? error.getCause() : error;
                    serverFailed = true;
                    record("Server update check failed: " + cause.getClass().getSimpleName());
                    logThrowable("update", "Server update check failed", cause);
                }
            }
            boolean appFailure = appFailed;
            boolean success = !appFailure && !serverFailed;
            if (success) preferences.edit().putLong("lastSuccess", preferences.getLong("lastAppCheck", lastSuccess)).apply();
            boolean serverFresh = serverAnswered;
            postIfActive(() -> {
                if (serverFresh) lastServerCheckAt = SystemClock.elapsedRealtime();
                appCheckFailed = appFailure;
                updateChecking = false;
                updateChecked = success;
                updateCheckFailed = !success;
                showAvailableUpdate();
            });
        });
    }

    private UpdateChecker.ServerBuild cachedServerBuild() {
        SharedPreferences state = getSharedPreferences("server-update", MODE_PRIVATE);
        if (!updateRepository().equals(state.getString("repository", ""))) return null;
        return UpdateChecker.ServerBuild.from(state.getString("commit", ""), state.getString("sha256", ""));
    }

    private void cacheServerBuild(UpdateChecker.ServerBuild build) {
        SharedPreferences.Editor state = getSharedPreferences("server-update", MODE_PRIVATE).edit()
            .putString("repository", updateRepository());
        if (build == null) state.remove("commit").remove("sha256");
        else state.putString("commit", build.commit).putString("sha256", build.sha256);
        state.apply();
    }

    private void selectRuntimeUpdate() {
        if (runtimeMetadataChecking) return;
        runtimeMetadataChecking = true;
        runtimeFlow = LogFlow.restart(runtimeFlow, runtimeStatusInstalled ? "runtime-update" : "runtime-install",
            "app " + currentVersion() + ", wizard " + fullScreenWizard);
        refreshWizard();
        String repository = updateRepository();
        String installed = getSharedPreferences("setup", MODE_PRIVATE).getString("serverRevision", "");
        UpdateChecker.ServerBuild cached = cachedServerBuild();
        executeIfActive(updateExecutor, () -> {
            UpdateChecker.ServerBuild choice;
            try {
                choice = AppUpdater.checkServer(repository);
                cacheServerBuild(choice);
            } catch (Exception error) {
                choice = cached;
                record("Server update metadata unavailable: " + error.getClass().getSimpleName());
                logThrowable("update", "Server update metadata unavailable (cached " + (cached == null ? "none" : "build") + ")", error);
            }
            if (!installed.isEmpty() && choice == null && cached != null && installed.equals(cached.commit)) choice = cached;
            if (!installed.isEmpty() && choice == null) {
                runtimeFlow = LogFlow.end(runtimeFlow, "not started: the server update information is unavailable");
                postIfActive(() -> {
                    runtimeMetadataChecking = false;
                    reportError("UPDATE_FAILED", ErrorHints.UPDATE_INFO_UNAVAILABLE);
                    refreshWizard();
                });
                return;
            }
            UpdateChecker.ServerBuild selected = choice;
            postIfActive(() -> {
                runtimeMetadataChecking = false;
                if (updatePhase != Phase.IDLE || runtimeUpdateWaits()) {
                    runtimeFlow = LogFlow.end(runtimeFlow, "not started: busy" + busyFlags());
                    refreshWizard();
                    return;
                }
                LogFlow.step(runtimeFlow, "server build " + (selected == null ? "none" : LogDetail.prefix(selected.commit))
                    + " chosen; checking the services");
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
        if (tag == null || !canInstallAppUpdate()) return;
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install_return, Toast.LENGTH_LONG).show();
            getSharedPreferences("setup", MODE_PRIVATE).edit().putString("installAfterAllow", "app-update").apply();
            openSafely(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        // Installing replaces this app's process, and with it the game's connection.
        if (askBeforeClosingGame(GameGuard.Action.APP_UPDATE, this::installAppUpdate)) return;
        String repository = updateRepository();
        Context app = getApplicationContext();
        String flow = LogFlow.start("app-update", "to " + tag);
        // Runs outside this Activity: a rotation or a theme switch meanwhile shows the same download, never a second one.
        BackgroundJobs.Job started = BackgroundJobs.start(APP_UPDATE_JOB, tag, job -> {
            int[] shownPercent = {-2};
            File apk = AppUpdater.download(app, repository, tag, (done, total) -> {
                int percent = total > 0 ? (int) (done * 100 / total) : -1;
                if (percent == shownPercent[0]) return;
                shownPercent[0] = percent;
                job.progress(done, total);
            });
            LogFlow.step(flow, "downloaded " + LogDetail.bytes(apk.length()) + "; handing it to the installer");
            PendingIntent result = PendingIntent.getBroadcast(app, 0, new Intent(app, InstallResultReceiver.class),
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
            AppUpdater.install(app, apk, result);
        }, BackgroundJobs.THREAD);
        if (started == null) LogFlow.end(flow, "not started: an update download is still running");
        else appUpdateFlow = flow;
        syncJobs();
    }

    /** Mirrors the background downloads, also those an earlier Activity started, into the flags the screens read. */
    private void readJobs() {
        BackgroundJobs.Job app = BackgroundJobs.find(APP_UPDATE_JOB);
        appUpdating = app != null;
        if (app != null) appFraction = jobFraction(app);
        BackgroundJobs.Job dependency = BackgroundJobs.find(DEPENDENCY_JOB);
        dependencyBusy = dependency != null;
        if (dependency != null) {
            String title = Dependencies.Kind.valueOf(dependency.detail).title;
            dependencyStatus = dependency.done() > 0 ? getString(R.string.downloading_dep_mb, title, dependency.done() >> 20)
                : getString(R.string.downloading_dep, title);
            dependencyFraction = jobFraction(dependency);
        }
    }

    private static float jobFraction(BackgroundJobs.Job job) {
        return job.total() > 0 ? (float) job.done() / job.total() : -1f;
    }

    /** Takes a finished download's result once and shows the current state; runs on the UI thread. */
    private void syncJobs() {
        if (destroyed) return;
        boolean wasUpdating = appUpdating, wasBusy = dependencyBusy;
        BackgroundJobs.Job app = BackgroundJobs.collect(APP_UPDATE_JOB);
        BackgroundJobs.Job dependency = BackgroundJobs.collect(DEPENDENCY_JOB);
        readJobs();
        if (appUpdating && appProgress != null) appProgress.set("app", appFraction);
        if (dependencyBusy) {
            if (dependencyProgress != null) dependencyProgress.set("dependency", dependencyFraction);
            if (dependencyButton != null) dependencyButton.setText(dependencyStatus);
        }
        if (app != null) {
            appUpdateFlow = LogFlow.end(appUpdateFlow, app.error() == null ? "handed to the installer" : "failed: " + LogDetail.brief(app.error()));
            if (app.error() == null) record("Update " + app.detail + " handed to the installer");
            else reportError("APP_UPDATE", ErrorHints.describe(app.error()));
        }
        if (dependency != null) {
            dependencyFlow = LogFlow.end(dependencyFlow, dependency.error() == null ? "handed to the installer"
                : "failed: " + LogDetail.brief(dependency.error()));
            finishDependency(Dependencies.Kind.valueOf(dependency.detail), dependency.error());
        }
        if (app != null || appUpdating != wasUpdating) showAvailableUpdate();
        if (dependency != null || dependencyBusy != wasBusy) refreshWizard();
    }

    private void finishDependency(Dependencies.Kind kind, Throwable error) {
        if (error == null) {
            record(kind.title + " handed to the installer");
            dependencyFailures = 0;
            dependencyManualUrl = null;
            errorText = null;
            return;
        }
        String detail = kind.title + ": " + ErrorHints.describe(error);
        // The same button retries. After a repeat, a small link under the error offers the one APK this phone needs in
        // the browser; nothing opens by itself, since offline the browser would only fail too.
        dependencyFailures++;
        dependencyManualUrl = Dependencies.manualDownload(kind, dependencyFailures,
            ErrorHints.messageFor("DEPENDENCY", detail) == R.string.err_no_space,
            getSharedPreferences(AppUpdater.DEPENDENCY_PICKS, MODE_PRIVATE).getString(kind.name(), null));
        dependencyManualTitle = kind.title;
        LauncherLog.event("dependency", kind.title + " download failed " + dependencyFailures + " time(s); browser link "
            + (dependencyManualUrl == null ? "not offered" : "offered"));
        reportError("DEPENDENCY", detail);
    }

    private void openDependencyInBrowser(String url) {
        LauncherLog.event("dependency", "Opening the " + dependencyManualTitle + " APK link in the browser");
        try {
            startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(url)));
        } catch (ActivityNotFoundException | SecurityException ignored) {
            // No browser: the retry button above still works.
            logThrowable("ui", "No browser for the " + dependencyManualTitle + " APK link", ignored);
        }
    }

    private void refreshWizard() {
        updateWizardState();
        // Periodic refreshes wait while the custom-server address is being typed, so the field is not rebuilt under the
        // keyboard; taps on that screen still render themselves.
        if (!typingAddress()) render();
    }

    /** Works out the setup step and whether the setup wizard fills the screen, without building the screen. */
    private void updateWizardState() {
        SetupFlow.Step oldStep = wizardStep;
        SetupFlow.Step oldBase = wizardBase;
        boolean oldFull = fullScreenWizard;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        SetupFlow.State current = new SetupFlow.State();
        current.termuxInstalled = installed(TERMUX_PACKAGE);
        current.termuxPermission = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
        current.termuxReady = termuxStatusReady;
        current.bootstrapOpened = setup.getBoolean("bootstrapOpened", false);
        current.runtimeInstalled = termuxStatusReady && runtimeStatusInstalled;
        List<String> clients = installedClients();
        reconcileRegion(clients);
        current.clientInstalled = installed(ClientPackages.choose(selectedRegion().name, clients, selectedRegion().packageName));
        clientInstalled = current.clientInstalled;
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
        current.checking = installAfterStatus || runtimeMetadataChecking || installWhenTermuxAnswers || batteryInstallPending;
        wizardStep = SetupFlow.next(current);
        boolean pending = SetupFlow.setupPending(current) && !setup.getBoolean("setupSkipped", false);
        boolean noClient = wizardBase == SetupFlow.Step.NO_CLIENT && !noClientDismissed && playStep == 0;
        fullScreenWizard = pending || noClient || setupFinished;
        if (dependencyBusy) wizardStep = SetupFlow.Step.BUSY;
        if (oldStep != wizardStep || oldBase != wizardBase || oldFull != fullScreenWizard) {
            LauncherLog.event("wizard", "step " + oldStep + " -> " + wizardStep + ", base " + oldBase + " -> " + wizardBase
                + ", full screen " + oldFull + " -> " + fullScreenWizard + "; termuxInstalled=" + current.termuxInstalled
                + " permission=" + current.termuxPermission + " termuxReady=" + current.termuxReady
                + (termuxStatusAssumed ? "(assumed)" : "") + " bootstrapOpened=" + current.bootstrapOpened
                + " runtimeInstalled=" + current.runtimeInstalled + " clientInstalled=" + current.clientInstalled
                + " busy=" + current.busy + " playing=" + current.playing + " checking=" + current.checking + " pending=" + pending
                + " skipped=" + setup.getBoolean("setupSkipped", false) + " noClient=" + noClient
                + " setupFinished=" + setupFinished + " setupFailed=" + setupFailed + " dependencyBusy=" + dependencyBusy
                + " region=" + selectedRegion().name);
        }
    }

    /**
     * When a game appears that was not installed before and the selected region has none, switch to the region of the
     * game that is there: otherwise "Game not found" would stay up after the user installed another region's game.
     * Only a newly seen install does this, so a region picked on purpose before its game is downloaded stays picked.
     */
    private void reconcileRegion(List<String> installedNow) {
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        java.util.Set<String> now = new java.util.TreeSet<>(installedNow);
        if (!setup.contains("knownClients")) {
            // First look (a fresh install or an update from a version without this list): what is installed now is not
            // "new", so a region the user picked on purpose stays picked.
            setup.edit().putStringSet("knownClients", now).apply();
            return;
        }
        java.util.Set<String> known = setup.getStringSet("knownClients", java.util.Collections.emptySet());
        if (known.containsAll(now)) {
            if (!known.equals(now)) setup.edit().putStringSet("knownClients", now).apply();
            return;
        }
        // During a play nothing switches; the install stays "new" until the next look after it.
        if (playStep != 0) return;
        setup.edit().putStringSet("knownClients", now).apply();
        String[] names = new String[REGIONS.length];
        for (int index = 0; index < REGIONS.length; index++) names[index] = REGIONS[index].name;
        int region = ClientPackages.reconcileRegion(names, installedNow, selectedRegionIndex);
        if (region < 0 || region == selectedRegionIndex) return;
        LauncherLog.event("region", "Region " + selectedRegion().name + " has no game installed; switched to " + REGIONS[region].name
            + " (installed clients " + now + ")");
        stopRelayVpn();
        selectedRegionIndex = region;
        getPreferences(MODE_PRIVATE).edit().putString("regionPackage", REGIONS[region].packageName).apply();
        notice = getString(R.string.region_switched, REGIONS[region].name);
    }

    private boolean typingAddress() {
        return screen == Screen.REGION && renderedScreen == Screen.REGION && addressField != null && addressField.hasFocus();
    }

    /** Whether coming back to the launcher asks Termux for the status again (see PollPlan.statusCheckDue). */
    private boolean termuxStatusDueOnReturn(SharedPreferences setup) {
        long now = SystemClock.elapsedRealtime();
        boolean answeredHere = termuxStatusReady && !termuxStatusAssumed;
        boolean setupPending = setup.getBoolean("bootstrapOpened", false) || installAfterStatus || installWhenTermuxAnswers
            || updatePhase != Phase.IDLE;
        boolean sameTermux = setup.getLong("termuxReadyInstall", -2) == termuxInstallTime();
        // The uninstall screen's server-data step clears the kept answer: that asks again too.
        boolean installed = runtimeStatusInstalled && setup.getBoolean("runtimeInstalled", false)
            && !setup.getBoolean("serverDataDeleted", false);
        if (PollPlan.statusCheckDue(answeredHere, installed, setupPending, sameTermux, now, termuxStatusAt)) return true;
        LauncherLog.event("termux", "Back in front: Termux's status from " + seconds(now - termuxStatusAt)
            + " ago is kept (server installed, same Termux); asked again after " + seconds(PollPlan.STATUS_FRESH_MS));
        return false;
    }

    /** Asks Termux for the server's status (answered as STATUS_ACTION); false when the question could not be sent. */
    private boolean checkTermuxStatus() {
        if (!installed(TERMUX_PACKAGE) || packageDisabled(TERMUX_PACKAGE)
            || checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) return false;
        return runTermuxCommand(TermuxCommands.status(), new Intent(STATUS_ACTION));
    }

    private void queryRuntimeState() {
        if (!runTermuxCommand(TermuxCommands.state(), new Intent(RUNTIME_STATE_ACTION)))
            TermuxResultReceiver.clear(this, RUNTIME_STATE_ACTION);
    }

    private boolean runSetupCommand(String[] args, Intent result) {
        return runTermuxCommand(TermuxCommands.setup(args), result);
    }

    private boolean runTermuxCommand(String[] args, Intent result) {
        boolean sent = TermuxCommands.run(this, args, result);
        logDispatch(result == null ? null : result.getAction(), args, sent, sent ? null : termuxRefusal());
        return sent;
    }

    private void installDependency(Dependencies.Kind kind) {
        if (!canInstallAppUpdate()) return;
        String deviceIssue = Dependencies.deviceIssue(android.os.Build.SUPPORTED_ABIS, freeBytes(getCacheDir()), kind);
        if (deviceIssue != null) {
            reportError("DEPENDENCY", deviceIssue);
            return;
        }
        if (!getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_install_return, Toast.LENGTH_LONG).show();
            // Coming back with the switch on carries on by itself (onStart); coming back without it asks nothing again.
            getSharedPreferences("setup", MODE_PRIVATE).edit().putString("installAfterAllow", kind.name()).apply();
            openSafely(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
            return;
        }
        Context app = getApplicationContext();
        dependencyManualUrl = null;
        String flow = LogFlow.start("dependency", kind.name());
        BackgroundJobs.Job started = BackgroundJobs.start(DEPENDENCY_JOB, kind.name(), job -> {
            long[] shownStep = {-2};
            File apk = AppUpdater.downloadDependency(app, kind, (done, total) -> {
                long step = total > 0 ? done * 100 / total : done >> 20;
                if (step == shownStep[0]) return;
                shownStep[0] = step;
                job.progress(done, total);
            });
            LogFlow.step(flow, "downloaded " + LogDetail.bytes(apk.length()) + "; handing it to the installer");
            PendingIntent result = PendingIntent.getBroadcast(app, 0, new Intent(app, InstallResultReceiver.class),
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_MUTABLE);
            AppUpdater.install(app, apk, kind.packageName, result);
        }, BackgroundJobs.THREAD);
        if (started == null) LogFlow.end(flow, "not started: a download is still running");
        else dependencyFlow = flow;
        // Once this Termux is installed, Android's "Allow Termux control" question follows by itself (see
        // askTermuxPermissionIfJustInstalled), sparing the player one tap.
        if (started != null && kind == Dependencies.Kind.TERMUX) {
            getSharedPreferences("setup", MODE_PRIVATE).edit().putLong("termuxInstallStartedAt", System.currentTimeMillis()).apply();
        }
        syncJobs();
    }

    /**
     * Space a download can use, counting cached data Android will clear on its own; a phone full of other apps' caches
     * is not "full". Falls back to the plain free space when the storage cannot say.
     */
    private long freeBytes(File directory) {
        try {
            android.os.storage.StorageManager storage = getSystemService(android.os.storage.StorageManager.class);
            if (storage != null) return storage.getAllocatableBytes(storage.getUuidForPath(directory));
        } catch (IOException | RuntimeException ignored) {
            // Unknown volume or a vendor that refuses: the plain figure below is still honest, only more cautious.
            logThrowable("app", "Allocatable space unknown; using usable space", ignored);
        }
        return directory.getUsableSpace();
    }

    /** Back from "Install unknown apps": carry on with the install the user asked for, once, if the switch is now on. */
    private void resumeInstallAfterAllow() {
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        String pending = setup.getString("installAfterAllow", null);
        if (pending == null) return;
        setup.edit().remove("installAfterAllow").apply();
        if (!getPackageManager().canRequestPackageInstalls()) return;
        if (pending.equals("app-update")) {
            installAppUpdate();
            return;
        }
        if (LauncherDebug.isEnabled(this)) {
            for (String prefix : new String[] {"local-apk:", "official-apk:"}) {
                if (pending.startsWith(prefix) && ClientPackages.region(pending.substring(prefix.length())) != null) {
                    chooseGameApks(pending.substring(prefix.length()), prefix.equals("local-apk:"));
                    return;
                }
            }
        }
        for (Dependencies.Kind kind : Dependencies.Kind.values()) {
            if (kind.name().equals(pending) && !installed(kind.packageName)) installDependency(kind);
        }
    }

    private void copyBootstrap() {
        ClipboardManager clipboard = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        clipboard.setPrimaryClip(ClipData.newPlainText("Termux command", SetupFlow.BOOTSTRAP_COMMAND));
        getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("bootstrapOpened", true).apply();
        Toast.makeText(this, R.string.copied_paste, Toast.LENGTH_LONG).show();
        Intent termux = getPackageManager().getLaunchIntentForPackage(TERMUX_PACKAGE);
        try {
            if (termux != null) startActivity(termux);
        } catch (ActivityNotFoundException | SecurityException blocked) {
            // Termux disabled or blocked by a vendor's app lock: the command is copied; the wizard's step stays to open it.
            logThrowable("wizard", "Termux could not be opened after copying the command", blocked);
        }
        refreshWizard();
    }

    private void onWizard() {
        switch (wizardStep) {
            case TERMUX_MISSING:
                if (installed(TERMUX_PACKAGE)) {
                    // The step on screen is older than the install that just finished: move on, never download it again.
                    LauncherLog.event("wizard", "Install Termux tapped but Termux is already installed; setup step looked up again");
                    refreshWizard();
                    break;
                }
                installDependency(Dependencies.Kind.TERMUX);
                break;
            case TERMUX_PERMISSION:
                requestTermuxPermissionWithFallback();
                break;
            case TERMUX_BOOTSTRAP:
                copyBootstrap();
                break;
            case TERMUX_CONFIRM:
                // Termux only answers once the pasted command has run: ask it first instead of starting an install that
                // Termux would refuse without a word.
                errorText = null;
                installAfterStatus = true;
                ui.removeCallbacks(bootstrapCheckTimeout);
                armTimer("bootstrap");
                ui.postDelayed(bootstrapCheckTimeout, BOOTSTRAP_CHECK_MS);
                checkTermuxStatus();
                refreshWizard();
                break;
            case RUNTIME:
                setupFailed = false;
                errorText = null;
                requestRuntimeUpdate();
                break;
            case NO_CLIENT:
                openGameDownload();
                break;
            case CHECKING:
                LauncherLog.event("wizard", "Tap ignored: a check is still running (installAfterStatus=" + installAfterStatus
                    + " runtimeMetadataChecking=" + runtimeMetadataChecking + ")");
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
            LauncherLog.event("play", "Play cancelled at step " + playStep);
            playFlow = LogFlow.end(playFlow, "cancelled by the user at play step " + playStep);
            playStep = 0;
            preloadPlayRegion = null;
            preloadWaitingForProbe = false;
            playWaitingForProbe = false;
            refreshWizard();
            return;
        }
        if (!askPlayQuestions()) return;
        if (serviceProbeStale()) {
            playBegun = false;
            playFlow = LogFlow.restart(playFlow, "play", "region " + selectedRegion().name + "; waiting for a fresh service check");
            LauncherLog.event("play", "Play waits for a fresh service check (last one "
                + (lastServiceCheckAt == 0 ? "never" : seconds(SystemClock.elapsedRealtime() - lastServiceCheckAt) + " ago") + ")");
            playWaitingForProbe = true;
            checkServices();
            return;
        }
        beginPlay();
    }

    /**
     * Asks, at the PLAY tap, the system questions PLAY needs: the notification permission once (never blocking PLAY),
     * then the VPN consent, so that no dialog pops up minutes later once the server is ready. False while a question is
     * on screen; its answer carries the PLAY on (see onRequestPermissionsResult and onActivityResult).
     */
    private boolean askPlayQuestions() {
        boolean vpnAnswered = playVpnAnswered;
        playVpnAnswered = false;
        boolean notificationsNeeded = android.os.Build.VERSION.SDK_INT >= 33
            && checkSelfPermission("android.permission.POST_NOTIFICATIONS") != PackageManager.PERMISSION_GRANTED;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        Intent consent;
        try {
            consent = vpnAnswered ? null : VpnService.prepare(this);
        } catch (RuntimeException blocked) {
            vpnBlocked(blocked, "at the PLAY tap");
            return false;
        }
        PlayGate.Step step = PlayGate.next(notificationsNeeded, setup.getBoolean("notificationsAsked", false),
            installed(clientPackage(selectedRegion())), consent != null, playQuestion != 0);
        switch (step) {
            case WAIT:
                LauncherLog.event("play", "PLAY tap ignored: still waiting for the answer to " + requestName(playQuestion));
                return false;
            case ASK_NOTIFICATIONS:
                // Asked once, ever: a refusal is not asked again, and PLAY goes on either way.
                setup.edit().putBoolean("notificationsAsked", true).apply();
                playQuestion = NOTIFICATION_PERMISSION_REQUEST;
                LauncherLog.event("play", "PLAY asks for the notification permission first (any answer goes on)");
                requestPermissions(new String[] {"android.permission.POST_NOTIFICATIONS"}, NOTIFICATION_PERMISSION_REQUEST);
                return false;
            case ASK_VPN:
                try {
                    startActivityForResult(consent, PLAY_VPN_REQUEST);
                    playQuestion = PLAY_VPN_REQUEST;
                    LauncherLog.event("play", "PLAY asks for the VPN consent before starting the server");
                    return false;
                } catch (RuntimeException unavailable) {
                    // The consent screen could not open here: the start goes on and asks again once the server is up.
                    logThrowable("vpn", "VPN consent screen could not open at the PLAY tap", unavailable);
                    return true;
                }
            default:
                return true;
        }
    }

    /** The answer to a question {@link #askPlayQuestions} asked: PLAY goes on from where the tap left it. */
    private void continuePlayAfterQuestion(String answer) {
        LauncherLog.event("play", answer + "; " + (playStep == 0 ? "PLAY goes on" : "PLAY already running (step " + playStep + ")"));
        if (playStep == 0) togglePlay();
    }

    private boolean serviceProbeStale() {
        return onlineServices < 0 || lastServiceCheckAt == 0
            || SystemClock.elapsedRealtime() - lastServiceCheckAt >= IDLE_PROBE_INTERVAL_MS;
    }

    private boolean beginPlay() {
        playBegun = false;
        if (playFlow == null) {
            playFlow = LogFlow.start(preloadPlayRegion == null ? "play" : "play-preload", "region " + selectedRegion().name);
        } else {
            LogFlow.step(playFlow, "service check done (" + onlineServices + " services online)");
        }
        if (updatePhase != Phase.IDLE || startDeadline != 0 || accountDeleting || maintenanceRequested || accountChanging) {
            LauncherLog.event("play", "Play not started: busy" + busyFlags());
            playFlow = LogFlow.end(playFlow, "not started: busy" + busyFlags());
            return false;
        }
        if (!servicesReady() && customServer() && customAddress() == null) {
            playFlow = LogFlow.end(playFlow, "not started: the custom server address is invalid");
            reportError("PUBLIC_ADDRESS", "Custom server address is invalid");
            return false;
        }
        if (preloadPlayRegion != null && !servicesReady()
                && ((onlineServices > 0 && !remoteStopped())
                    || "legacy".equals(getSharedPreferences("setup", MODE_PRIVATE).getString("runtimeVersion", "")))) {
            LauncherLog.event("play", "Preload play not started: the server is partly up or too old (" + onlineServices + " services)");
            playFlow = LogFlow.end(playFlow, "not started: the server is partly up or too old");
            return false;
        }
        // Before the server or the VPN starts: a game whose MOD change did not finish, or whose files still send its login
        // to another server (an older version's server connection MOD), is stopped here.
        if (preloadPlayRegion == null && modsBlockPlay()) {
            playFlow = LogFlow.end(playFlow, "not started: the game's MOD files are unfinished or point at another server");
            return false;
        }
        playStep = 1;
        playSawStart = false;
        errorText = null;
        LauncherLog.event("play", "Play started: servicesReady=" + servicesReady() + " customServer=" + customServer()
            + " playerSynced=" + playerSynced + " preload=" + preloadPlayRegion + " region=" + selectedRegion().name);
        playBegun = true;
        LogFlow.step(playFlow, "play step 1: services " + (servicesReady() ? "ready" : "starting") + ", player "
            + (playerSynced ? "synced" : "not synced yet"));
        if (!servicesReady()) runTermuxStack(false);
        if (serviceUp[0] && !playerSynced && !playerSyncing && !accountChanging) syncPlayers();
        refreshWizard();
        advancePlay();
        return true;
    }

    private void requestPreparedPreloadLaunch(String region) {
        if (!selectedRegion().name.equals(region) || playStep != 0 || startDeadline != 0
                || updatePhase != Phase.IDLE || accountDeleting || maintenanceRequested || accountChanging) {
            setClientCdnNotice(region, getString(R.string.client_manage_preload_relay_pending), true);
            return;
        }
        preloadPlayRegion = region;
        setClientCdnNotice(region, getString(R.string.client_manage_preload_connecting), false);
        if (serviceProbeStale()) {
            preloadWaitingForProbe = true;
            checkServices();
        } else {
            startPreparedPreloadPlay();
        }
    }

    private void startPreparedPreloadPlay() {
        preloadWaitingForProbe = false;
        String region = preloadPlayRegion;
        if (region == null) return;
        if (playStep != 0 || !selectedRegion().name.equals(region) || !beginPlay()) {
            preloadPlayRegion = null;
            setClientCdnNotice(region, getString(R.string.client_manage_preload_relay_pending), true);
        }
    }

    private void advancePlay() {
        if (playStep == 0 || updatePhase != Phase.IDLE) return;
        if (lastServiceCheckAt == 0 || SystemClock.elapsedRealtime() - lastServiceCheckAt >= IDLE_PROBE_INTERVAL_MS) {
            checkServices();
            return;
        }
        if (playStep == 2 && !servicesReady()) {
            playFlow = LogFlow.end(playFlow, "stopped: the services went down at play step 2");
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
                LogFlow.step(playFlow, "play step 2: services and player ready");
                playStep = 2;
                if (!GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()))) {
                    prepareVpn();
                    return;
                }
            } else if (playSawStart) {
                playFlow = LogFlow.end(playFlow, "stopped: the server start ended without every service ready");
                playStep = 0;
                refreshWizard();
                return;
            } else {
                return;
            }
        }
        if (playStep == 2 && playerReady() && GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()))) {
            // Taken before playStep goes to 0, so that a screen update meanwhile does not end it as stopped.
            String flow = playFlow;
            playFlow = null;
            playStep = 0;
            String preloadRegion = preloadPlayRegion;
            preloadPlayRegion = null;
            LogFlow.step(flow, "relay connected; opening the game");
            if (preloadRegion == null) {
                LogFlow.end(flow, launchGame(selectedRegion()) ? "game launched" : "the game could not be opened");
            } else if (selectedRegion().name.equals(preloadRegion)
                    && watchPreloadCompatibility(preloadRegion, clientPackage(selectedRegion()))
                    && openInstalledGame(clientPackage(selectedRegion()))) {
                setClientCdnNotice(preloadRegion, getString(R.string.client_manage_preload_launched), false);
                LogFlow.end(flow, "preloaded game launched");
            } else {
                setClientCdnNotice(preloadRegion, getString(R.string.client_manage_preload_relay_pending), true);
                LogFlow.end(flow, "preloaded game not launched: region changed, compatibility check not sent or launch failed");
            }
            refreshWizard();
        }
    }

    private boolean watchPreloadCompatibility(String region, String gamePackage) {
        PreloadCompatibility plan = preloadCompatibility;
        preloadCompatibility = null;
        if (plan == null) return true;
        if (!region.equals(plan.region())) return false;
        Intent callback = new Intent(PRELOAD_COMPAT_RESULT).putExtra("region", region);
        String[] compat = {"compat", gamePackage, region.toLowerCase(java.util.Locale.ROOT), plan.version(),
            plan.build(), plan.matrixHash()};
        try {
            if (ClientCdnCommand.run(this, java.util.UUID.randomUUID().toString().replace("-", ""), compat, callback)) {
                logDispatch(PRELOAD_COMPAT_RESULT, compat, true, null);
                return true;
            }
            logDispatch(PRELOAD_COMPAT_RESULT, compat, false, termuxRefusal());
        } catch (IOException error) {
            android.util.Log.w("CradleApkSwap", "Could not start preload compatibility", error);
            logThrowable("termux", "Preload compatibility check not sent", error);
        }
        TermuxResultReceiver.clear(this, PRELOAD_COMPAT_RESULT);
        return false;
    }

    private boolean launchGame(RegionProfile region) {
        String gamePackage = clientPackage(region);
        android.content.pm.PackageInfo info;
        try { info = getPackageManager().getPackageInfo(gamePackage, 0); }
        catch (PackageManager.NameNotFoundException error) { reportError("MOD_CLIENT", "Game package not found: " + gamePackage); return false; }
        if (!modsReady(gamePackage, info)) return false;
        return openInstalledGame(gamePackage);
    }

    private static final String MODS_OTHER_SERVER = "An older server connection MOD in the game's files points at another server";
    private static final String MODS_UNFINISHED = "The last MOD apply or restore failed or never answered";

    /** True, with the error shown, when the selected game is installed but its MOD files keep it from playing now. */
    private boolean modsBlockPlay() {
        String gamePackage = clientPackage(selectedRegion());
        android.content.pm.PackageInfo info;
        try { info = getPackageManager().getPackageInfo(gamePackage, 0); }
        catch (PackageManager.NameNotFoundException missing) { return false; }
        return !modsReady(gamePackage, info);
    }

    /** True when the applied MODs let the game open; otherwise shows why and what to do. */
    private boolean modsReady(String gamePackage, android.content.pm.PackageInfo info) {
        SharedPreferences state = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        // An unfinished MOD change on an earlier install of the game left nothing behind: the game's files are original.
        String applied = pendingFromEarlierInstall(gamePackage, state) ? ModSelection.CLEAN : state.getString(gamePackage, ModSelection.CLEAN);
        ModSelection.Play play = ModSelection.play(applied, customServer(), customAddress(),
            state.getLong(gamePackage + ".version", -1), info.getLongVersionCode(),
            state.getLong(gamePackage + ".installed", -1), info.firstInstallTime);
        if (play == ModSelection.Play.UNFINISHED) reportError("MOD_UNFINISHED", MODS_UNFINISHED);
        else if (play == ModSelection.Play.OTHER_SERVER) reportError("MOD_STALE", MODS_OTHER_SERVER);
        return play == ModSelection.Play.READY;
    }

    private boolean openInstalledGame(String gamePackage) {
        Intent launch = getPackageManager().getLaunchIntentForPackage(gamePackage);
        if (launch == null) {
            reportError("LAUNCH", "Game cannot be opened");
            return false;
        }
        record("Launching game");
        try {
            startActivity(launch);
        } catch (ActivityNotFoundException | SecurityException error) {
            logThrowable("play", "Game could not be opened", error);
            reportError("LAUNCH", ErrorHints.describe(error));
            return false;
        }
        return true;
    }

    private boolean packageDisabled(String packageName) {
        try {
            return !getPackageManager().getApplicationInfo(packageName, 0).enabled;
        } catch (PackageManager.NameNotFoundException ignored) {
            return false;
        }
    }

    /** When this copy of Termux was installed, or -1 without it: a reinstalled Termux has to be set up again. */
    private long termuxInstallTime() {
        try {
            return getPackageManager().getPackageInfo(TERMUX_PACKAGE, 0).firstInstallTime;
        } catch (PackageManager.NameNotFoundException ignored) {
            return -1;
        }
    }

    /**
     * A new Activity knows nothing until Termux answers the status check, which takes a Termux round trip and longer on a
     * slow phone, or never comes when Termux is kept from starting. Without this a phone that was set up long ago opened on the
     * paste step every time, and "I pasted it" then asked to paste again. What Termux said last time stands until it answers,
     * as long as it is still the same copy of Termux.
     */
    private void assumeLastTermuxStatus(SharedPreferences setup) {
        if (termuxStatusReady || !setup.getBoolean("termuxReady", false)) return;
        long installedAt = termuxInstallTime();
        if (installedAt < 0 || setup.getLong("termuxReadyInstall", -2) != installedAt) return;
        termuxStatusReady = true;
        termuxStatusAssumed = true;
        runtimeStatusInstalled = setup.getBoolean("runtimeInstalled", false);
        LauncherLog.event("termux", "Termux status assumed from the last answer until Termux answers: runtimeInstalled="
            + runtimeStatusInstalled + " runtimeVersion=" + setup.getString("runtimeVersion", "none"));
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
        if (startDeadline != 0 || accountDeleting || maintenanceRequested || accountChanging) {
            LauncherLog.event("server", (stopRequested ? "Stop" : "Start") + " not requested: busy" + busyFlags());
            return;
        }
        if (!stopRequested && "legacy".equals(getSharedPreferences("setup", MODE_PRIVATE).getString("runtimeVersion", ""))) {
            playStep = 0;
            requestRuntimeUpdate();
            return;
        }
        if (!stopRequested && customServer() && customAddress() == null) {
            reportError("PUBLIC_ADDRESS", "Custom server address is invalid");
            endPlayIfNotStarted(false, false, "the custom server address is invalid");
            return;
        }
        boolean replace = !stopRequested && onlineServices > 0 && !servicesReady() && !remoteStopped();
        LauncherLog.event("server", (stopRequested ? "Stop" : replace ? "Restart (partly up: " + onlineServices + " services)" : "Start")
            + " requested; customServer=" + customServer() + " runtime=" + runtimeState.mode);
        StackRequest request = dispatchStack(stopRequested || replace, replace);
        if (!stopRequested) endPlayIfNotStarted(request == StackRequest.SENT, request == StackRequest.ASKED,
            "the server start request did not reach Termux");
    }

    /** Whether a start/stop request reached Termux, waits for the Termux permission dialog, or was not sent at all. */
    private enum StackRequest { SENT, ASKED, NOT_SENT }

    /**
     * Ends play step 1 when the server start it waits for was never requested: without this the button stays on
     * "Cancel" beside the error for good. Once the cause is fixed (the "Allow" fix, say), the next PLAY starts afresh.
     */
    private void endPlayIfNotStarted(boolean sent, boolean awaitingPermission, String reason) {
        int next = RuntimeState.playStepAfterStartRequest(playStep, sent, awaitingPermission);
        if (next == playStep) return;
        LauncherLog.event("play", "Play stopped at step " + playStep + ": " + reason);
        playFlow = LogFlow.end(playFlow, "stopped: " + reason);
        playStep = next;
        playBegun = false;
        String preload = preloadPlayRegion;
        preloadPlayRegion = null;
        if (preload != null) setClientCdnNotice(preload, getString(R.string.client_manage_preload_relay_pending), true);
        refreshWizard();
    }

    /** Stops the server stack and starts it again, the one step that brings back a relay that would not start. */
    private void restartServer(boolean thenPlay) {
        if (startDeadline != 0 || updatePhase != Phase.IDLE || accountDeleting || maintenanceRequested || accountChanging) {
            LauncherLog.event("server", "Restart not requested: busy" + busyFlags());
            return;
        }
        lastTimedOut = false;
        errorText = null;
        notice = null;
        playStep = 0;
        dispatchStack(true, true);
        // Only a restart that was actually sent carries the play on; a refused one leaves its own error.
        playAfterRestart = thenPlay && startDeadline != 0;
        playAfterRestartAt = SystemClock.elapsedRealtime();
        LauncherLog.event("play", "Restart " + (startDeadline != 0 ? "requested" : "not sent")
            + (playAfterRestart ? "; the game opens once the server is up again" : ""));
        render();
    }

    private StackRequest dispatchStack(boolean stopRequested, boolean restart) {
        if (!termuxReadyForCommand()) return StackRequest.NOT_SENT;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION},
                stopRequested && !restart ? TERMUX_STOP_PERMISSION_REQUEST : TERMUX_PERMISSION_REQUEST);
            return StackRequest.ASKED;
        }
        String target = customAddress();
        if (!stopRequested && customServer() && target == null) {
            playStep = 0;
            reportError("PUBLIC_ADDRESS", "Custom server address is invalid");
            return StackRequest.NOT_SENT;
        }
        String proxy = outboundProxy();
        if (!stopRequested && proxy == null) {
            errorText = getString(R.string.outbound_proxy_invalid);
            playStep = 0;
            if (playAfterRestart) LauncherLog.event("play", "Play after restart dropped: the outbound proxy setting is invalid");
            playAfterRestart = false;
            render();
            return StackRequest.NOT_SENT;
        }
        String[] args = stopRequested ? new String[] {"stop"}
            : OutboundProxy.arguments(customServer(), target, proxy);
        String flow = LogFlow.restart(serverFlow, stopRequested ? (restart ? "server-restart" : "server-stop") : "server-start",
            "custom server " + customServer() + ", runtime " + runtimeState.mode + ", " + onlineServices + " services online");
        boolean online = !stopRequested && !customServer() && onlineWanted();
        if (!runTermuxCommand(TermuxCommands.start(online, LauncherDebug.relayTrace(this), LauncherDebug.relayHttps(this), args),
                stopRequested ? null : new Intent(STACK_START_ACTION))) {
            serverFlow = LogFlow.end(flow, "not sent: Termux service not found");
            reportError("TERMUX_SERVICE", "Termux service not found");
            return StackRequest.NOT_SENT;
        }
        serverFlow = flow;
        if (!stopRequested) getSharedPreferences("outbound-proxy", MODE_PRIVATE).edit().putString("applied", proxy).apply();
        if (!stopRequested) {
            onlinePrefs().edit().putBoolean("applied", online).apply();
            LauncherLog.event("online", "Server start asked with online play " + (online ? "on" : "off"));
        }
        restartStackAfterStop = restart;
        startRequestedAt = SystemClock.elapsedRealtime();
        startDeadline = SystemClock.elapsedRealtime() + START_TIMEOUT_MS;
        startProgress = onlineServices;
        stopping = stopRequested;
        stoppingRemote = stopRequested && runtimeState.mode == RuntimeState.Mode.REMOTE;
        if (stopping) stopRelayVpn();
        lastTimedOut = false;
        record(stopping ? "Server stop requested" : "Server start requested");
        refreshServerButton();
        checkServices();
        return StackRequest.SENT;
    }

    /** An update the user started by hand: a PLAY that asked for one earlier (and was cancelled) must not open the game after it. */
    private void requestRuntimeUpdateByUser() {
        if (playUpdateAskedAt != 0) LauncherLog.event("play", "Server update started by hand: the earlier PLAY no longer opens the game after it");
        playUpdateAskedAt = 0;
        requestRuntimeUpdate();
    }

    private void requestRuntimeUpdate() {
        if (batteryInstallPending || updatePhase != Phase.IDLE || runtimeUpdateWaits()) {
            LauncherLog.event("update", "Runtime update not started: busy" + busyFlags());
            return;
        }
        if (!termuxReadyForCommand()) return;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_UPDATE_PERMISSION_REQUEST);
            return;
        }
        // A phone that cannot run the server gets its answer straight away (dispatchRuntimeUpdate), not questions about a
        // download that never happens.
        boolean deviceFits = Dependencies.serverIssue(android.os.Build.SUPPORTED_ABIS) == null;
        if (deviceFits && askBatteryBeforeFirstInstall()) return;
        // Asked before the close-the-game question, so "Continue" there carries on without asking this again.
        String meteredJob = "server files for " + currentVersion();
        if (deviceFits && askBeforeMeteredDownload(meteredJob, -1, this::requestRuntimeUpdate)) return;
        // The update stops the server first.
        if (deviceFits && askBeforeClosingGame(GameGuard.Action.SERVER_UPDATE, this::requestRuntimeUpdate)) return;
        meteredDownload.finished(meteredJob);
        selectRuntimeUpdate();
    }

    /** Before the first server install, ask for both exemptions once, in order, before downloading anything. */
    private boolean askBatteryBeforeFirstInstall() {
        if (!termuxStatusReady || runtimeStatusInstalled) return false;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        while (true) {
            SetupFlow.BatteryTarget target = SetupFlow.nextBatteryTarget(runtimeStatusInstalled,
                setup.getBoolean("batteryAsked", false), TermuxBattery.limited(this),
                setup.getBoolean("launcherBatteryAsked", false), TermuxBattery.launcherLimited(this));
            if (target == SetupFlow.BatteryTarget.NONE) return false;
            batteryInstallPending = true;
            // A status answer can arrive before the launcher is in front; do not open system UI over another app.
            if (!visible || !windowFocused) {
                refreshWizard();
                return true;
            }
            boolean termux = target == SetupFlow.BatteryTarget.TERMUX;
            String packageName = termux ? TERMUX_PACKAGE : getPackageName();
            String app = termux ? "Termux" : getApplicationInfo().loadLabel(getPackageManager()).toString();
            setup.edit().putBoolean(termux ? "batteryAsked" : "launcherBatteryAsked", true).apply();
            batteryQuestion = termux ? TERMUX_BATTERY_SETUP_REQUEST : LAUNCHER_BATTERY_SETUP_REQUEST;
            LauncherLog.event("wizard", "Before first install: asking to let " + packageName + " run in the background");
            refreshWizard();
            try {
                startActivityForResult(TermuxBattery.request(packageName), batteryQuestion);
                return true;
            } catch (ActivityNotFoundException | SecurityException unavailable) {
                logThrowable("wizard", "Battery question unavailable for " + packageName, unavailable);
                try {
                    startActivityForResult(TermuxBattery.settings(), batteryQuestion);
                    Toast.makeText(this, getString(R.string.battery_setup_settings, app), Toast.LENGTH_LONG).show();
                    return true;
                } catch (ActivityNotFoundException | SecurityException missing) {
                    logThrowable("wizard", "Battery settings unavailable; continuing setup", missing);
                }
            }
            // Neither screen exists on this device. Do not leave the first install stuck on Checking.
            batteryQuestion = 0;
            batteryInstallPending = false;
            refreshWizard();
        }
    }

    private void resumeBatteryInstall() {
        if (!batteryInstallPending || batteryQuestion != 0 || !visible || !windowFocused || destroyed || isFinishing()) return;
        batteryInstallPending = false;
        // Recheck actual Termux readiness and eligibility after returning, rather than treating consent as success.
        if (termuxStatusReady && !runtimeStatusInstalled) requestRuntimeUpdate();
        refreshWizard();
    }

    private void dispatchRuntimeUpdate() {
        String deviceIssue = Dependencies.serverIssue(android.os.Build.SUPPORTED_ABIS);
        if (deviceIssue != null) {
            updatePhase = Phase.INSTALLING;
            finishRuntimeUpdate(false, deviceIssue);
            return;
        }
        String repository = updateRepository();
        String tag = UpdateChecker.TAG_PREFIX + currentVersion();
        String[] arguments;
        try (InputStream script = getAssets().open("update-runtime.sh")) {
            arguments = runtimeUpdate.prepare(script, repository, tag, selectedServerBuild);
        } catch (IOException exception) {
            logThrowable("update", "Runtime update script could not be prepared", exception);
            updatePhase = Phase.INSTALLING;
            finishRuntimeUpdate(false, exception.getMessage());
            return;
        }
        updatePhase = Phase.INSTALLING;
        startDeadline = 0;
        // An install writes server files again, so "deleted" from the uninstall screen no longer holds.
        getSharedPreferences("setup", MODE_PRIVATE).edit().remove("serverDataDeleted").apply();
        LogFlow.step(runtimeFlow, "update-runtime.sh prepared (" + arguments.length + " arguments); dispatching");
        updateDetail = getString(R.string.updating_runtime_to);
        updateStepLabel = null;
        updateStartedAt = SystemClock.elapsedRealtime();
        logFolderReadable = false;
        updateStatusProbeAt = 0;
        updateMissingAnswers = 0;
        updateFolderReadAt = 0;
        ui.removeCallbacks(updateProgressPoll);
        ui.postDelayed(updateProgressPoll, 2000);
        refreshServerButton();
        // Nothing reached Termux: its own fix (install, enable, allow, open Termux), never "check your connection".
        if (!runTermuxCommand(arguments, new Intent(UPDATE_ACTION).putExtra("operation", runtimeUpdate.operation())))
            finishRuntimeUpdate(false, termuxSendFailureCode(), "Runtime update could not be sent to Termux: " + termuxRefusal());
    }

    private void queryUpdateStatus() {
        String operation = runtimeUpdate.operation();
        if (!operation.isEmpty()) runTermuxCommand(runtimeUpdate.statusCommand(),
            new Intent(UPDATE_STATUS_ACTION).putExtra("operation", operation));
    }

    private void finishRuntimeUpdate(boolean success, String detail) {
        finishRuntimeUpdate(success, null, detail);
    }

    /** Ends the update; a failure is reported as {@code failureCode}, or as an update or first-install failure if null. */
    private void finishRuntimeUpdate(boolean success, String failureCode, String detail) {
        updateExitDetail = null;
        runtimeFlow = LogFlow.end(runtimeFlow, success ? "succeeded" : "failed: " + LogDetail.withoutAddresses(clip(detail, 300)));
        LauncherLog.event("update", "Runtime update " + (success ? "succeeded" : "failed") + " after "
            + (updateStartedAt == 0 ? "?" : seconds(SystemClock.elapsedRealtime() - updateStartedAt)) + " in phase " + updatePhase
            + ", install phase " + installPhase + ", progress " + (updateFraction < 0 ? "unknown" : Math.round(updateFraction * 100) + "%") + ", wizard=" + fullScreenWizard
            + (success ? "" : ", detail: " + clip(detail, 300)));
        boolean wasWizard = fullScreenWizard;
        String installedRevision = runtimeUpdate.serverRevision();
        updatePhase = Phase.IDLE;
        runtimeUpdate.finish();
        // A new server brings its own bundled MODs: the MOD list is read again.
        wantModList();
        TermuxResultReceiver.clear(this, UPDATE_ACTION);
        TermuxResultReceiver.clear(this, UPDATE_STATUS_ACTION);
        startDeadline = 0;
        ui.removeCallbacks(updateProgressPoll);
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        if (success) {
            // Counted, so that MODs applied before it without a content record are updated once (ModRefresh.outdated).
            setup.edit().putBoolean("termuxReady", true).putLong("termuxReadyInstall", termuxInstallTime()).putBoolean("runtimeInstalled", true)
                .putString("runtimeVersion", currentVersion()).putString("serverRevision", installedRevision).remove("serverDataDeleted")
                .putInt(RUNTIME_UPDATES, setup.getInt(RUNTIME_UPDATES, 0) + 1).apply();
            // The new server brings its own MODs, core and builder: the MODs in the game are updated once it is up. A list
            // asked for before the update ended may describe the old files: its answer is dropped and the list read again.
            modRefreshShizukuAsked = false;
            modListState = ModListState.IDLE;
            modListOperation = 0;
            setModRefreshDue(true, "the server was updated");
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
        // The setup's install screen has "Try again" under its message: a first install is not called a failed update.
        if (!success) reportError(failureCode != null ? failureCode : wasWizard ? "SERVER_INSTALL_FAILED" : "UPDATE_FAILED", detail);
        checkTermuxStatus();
        refreshServerButton();
        boolean playAfter = ServerUpdateFlow.playAfterUpdate(success, visible, playUpdateAskedAt, updateStartedAt);
        if (playUpdateAskedAt != 0) {
            LauncherLog.event("play", "Server update that PLAY asked for ended (" + (success ? "succeeded" : "failed") + "): "
                + (playAfter ? "the game opens once the server is up" : "the game is not opened (visible=" + visible + ")"));
        }
        playUpdateAskedAt = 0;
        if (ModSelection.restartAfterRuntimeUpdate(success)) runTermuxStack(false);
        else if (success) checkServices();
        if (playAfter && startDeadline != 0) {
            // The same promise as a restart from an error: the start opens the game when it is ready, and PLAY can cancel it.
            playAfterRestart = true;
            playAfterRestartAt = SystemClock.elapsedRealtime();
            render();
        }
        // The new MOD list is read now, while the server starts; the MOD update itself waits for the start to end.
        if (success) maybeRefreshMods();
    }

    private void runTermuxMods(ModSelection selection) {
        runTermuxMods(selection, false);
    }

    /**
     * Applies or restores MODs. {@code auto}: the MOD update the launcher starts by itself after a server update
     * (ModRefresh): it asks nothing, never closes the game (setup.sh "keep-game") and reports nothing on screen when it
     * cannot start; the MOD screen then offers "Update MODs". True when the command reached Termux.
     */
    private boolean runTermuxMods(ModSelection selection, boolean auto) {
        if (modBusy) return false;
        boolean restoring = selection.restoring();
        // The button is disabled meanwhile; this also stops a tap that came in before it re-rendered, and a permission
        // answer that arrives while another job started.
        ModFlow.Wait wait = modWait();
        if (wait != ModFlow.Wait.NONE) {
            LauncherLog.event("mod", "MOD " + (auto ? "update" : restoring ? "restore" : "apply") + " not started: waiting for " + wait
                + busyFlags());
            render();
            return false;
        }
        RegionProfile region = selectedRegion();
        String gamePackage = clientPackage(region);
        if (!installed(gamePackage)) {
            modNotSent(auto, "MOD_CLIENT", region.name + " client not installed");
            return false;
        }
        if (auto ? packageDisabled(TERMUX_PACKAGE) || !installed(TERMUX_PACKAGE) : !termuxReadyForCommand()) return false;
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) {
            if (auto) return false;
            pendingModSelection = selection;
            requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, TERMUX_MOD_PERMISSION_REQUEST);
            return false;
        }
        // Applying or restoring MODs stops the game (setup.sh: modctl stop); the launcher's own update never does.
        if (auto && GameProxyVpnService.isConnected()) {
            LauncherLog.event("mod", "MOD update not started: the game is connected");
            return false;
        }
        if (!auto && askBeforeClosingGame(GameGuard.Action.MODS, () -> runTermuxMods(selection))) return false;
        Intent command = new Intent("com.termux.RUN_COMMAND");
        command.setClassName(TERMUX_PACKAGE, "com.termux.app.RunCommandService");
        command.putExtra("com.termux.RUN_COMMAND_PATH", "/data/data/com.termux/files/usr/bin/bash");
        command.putExtra("com.termux.RUN_COMMAND_ARGUMENTS", selection.setupArguments(SETUP_PATH, gamePackage, auto));
        command.putExtra("com.termux.RUN_COMMAND_BACKGROUND", true);
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_LABEL", "Infinite Loop MODs");
        command.putExtra("com.termux.RUN_COMMAND_COMMAND_DESCRIPTION", "Builds and applies the selected client MODs.");
        // The MOD state before this command: put back when the command never reaches Termux, since nothing changed.
        SharedPreferences modState = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        // A pending state from an earlier install of the game describes nothing now: the game has its original files.
        String previousState = pendingFromEarlierInstall(gamePackage, modState) ? null : modState.getString(gamePackage, null);
        boolean markedPending = false;
        try {
            android.content.pm.PackageInfo info = getPackageManager().getPackageInfo(gamePackage, 0);
            Intent result = new Intent("jp.cradle.link.MOD_RESULT").putExtra("modCommandPackage", gamePackage)
                .putExtra("modCommandGateState", selection.appliedState()).putExtra("modCommandVersion", info.getLongVersionCode())
                .putExtra("modCommandInstallTime", info.firstInstallTime).putExtra("modRestoring", restoring)
                .putExtra("modCommandMods", selection.legacyModsState()).putExtra("modCommandModIds", selection.modsState())
                // Put back when the command fails before it touched the game's files (ModFlow.failedBeforeChange).
                .putExtra("modPreviousGate", previousState).putExtra("modAuto", auto)
                // What the build is made of (ModRefresh.fingerprint), from a list read since the last change only: an older
                // list may name files that were replaced since. None recorded is "unknown", never "outdated" by itself.
                .putExtra("modCommandFingerprint", modListState == ModListState.READ
                    ? ModRefresh.fingerprint(modCatalog(), selection.mods) : null)
                .putExtra("modCommandUpdates", getSharedPreferences("setup", MODE_PRIVATE).getInt(RUNTIME_UPDATES, 0));
            // The install it is pending for: a game installed again since has its original files (ModFlow.effectiveState).
            if (!modState.edit().putString(gamePackage, ModSelection.PENDING)
                    .putLong(gamePackage + ".pendingInstalled", info.firstInstallTime).commit()) {
                modNotSent(auto, "MOD_STALE", "Could not save the pending MOD state");
                return false;
            }
            markedPending = true;
            command.putExtra("com.termux.RUN_COMMAND_PENDING_INTENT", TermuxResultReceiver.pending(this, result));
            String[] modArguments = command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS");
            if (startForegroundService(command) == null) {
                logDispatch("jp.cradle.link.MOD_RESULT", modArguments, false, "startForegroundService returned null");
                restoreModState(gamePackage, previousState, "MOD command not sent");
                modNotSent(auto, "TERMUX_SERVICE", "Termux service not found");
                return false;
            }
            logDispatch("jp.cradle.link.MOD_RESULT", modArguments, true, null);
            // What the command was sent for, so an exported log shows which game, build and helpers a failure met.
            LauncherLog.event("mod", "MOD " + (auto ? "update (after a server update)" : restoring ? "restore" : "apply") + " sent for "
                + gamePackage + " (region " + region.name
                + ", version " + info.versionName + " / code " + info.getLongVersionCode() + ", installed at " + info.firstInstallTime
                + ", updated at " + info.lastUpdateTime + "); Shizuku " + ShizukuState.of(true, shizukuChecking, shizukuRunning,
                    shizukuUnauthorized) + " checked " + (SystemClock.elapsedRealtime() - shizukuCheckedAt) / 1000 + " s ago; Termux "
                + (TermuxBattery.limited(this) ? "battery-limited (Android may pause it while the screen is off)" : "not battery-limited")
                + "; MOD state before: " + (previousState == null ? "none" : ModSelection.PENDING.equals(previousState) ? "pending"
                    : ModSelection.leftoverConnection(previousState) ? "applied, with an older server connection MOD" : "applied"));
            modBusy = true;
            modProgressPhase = R.string.mod_phase_detect;
            modRestoring = restoring;
            modAuto = auto;
            // A new command starts its checks afresh: what an earlier one counted, or asked, is not about it.
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit().putBoolean(BUSY_MOD + ".restoring", restoring)
                .putBoolean(BUSY_MOD + ".auto", auto).remove(BUSY_MOD + BUSY_LIVENESS).apply();
            TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
            armBusyDeadline(BUSY_MOD, BusyDeadline.MOD_MS);
            // The launcher's own update leaves whatever the screen says alone; its progress shows as its own line.
            if (!auto) errorText = null;
            modLabelRes = restoring ? R.string.restoring : auto ? R.string.mods_updating : R.string.building;
            record(auto ? "Client MOD update requested" : "Client MOD command requested");
            render();
            return true;
        } catch (SecurityException exception) {
            logThrowable("termux", "MOD command not sent", exception);
            if (markedPending) restoreModState(gamePackage, previousState, "MOD command not sent");
            modNotSent(auto, "TERMUX_PERMISSION", ErrorHints.describe(exception));
        } catch (IllegalStateException exception) {
            logThrowable("termux", "MOD command not sent", exception);
            if (markedPending) restoreModState(gamePackage, previousState, "MOD command not sent");
            modNotSent(auto, "TERMUX_START_BLOCKED", ErrorHints.describe(exception));
        } catch (PackageManager.NameNotFoundException exception) {
            logThrowable("termux", "MOD command not sent", exception);
            if (markedPending) restoreModState(gamePackage, previousState, "MOD command not sent");
            modNotSent(auto, "MOD_CLIENT", exception.getClass().getSimpleName());
        }
        return false;
    }

    /** A MOD command that could not be sent: said on screen, except for the launcher's own update (logged; "Update MODs" stays). */
    private void modNotSent(boolean auto, String code, String detail) {
        if (auto) LauncherLog.event("mod", "MOD update not sent (" + code + "): " + detail + "; the MOD screen offers it");
        else reportError(code, detail);
    }

    /**
     * A MOD command that ended without success. The launcher's own update after a server update says nothing on screen:
     * the server update did succeed, the MOD screen offers "Update MODs", and a game left half changed is stopped
     * by PLAY's own MOD check (MOD_UNFINISHED) with its fix.
     */
    private void modFailed(boolean auto, String code, String detail) {
        if (!auto) {
            reportError(code, detail);
            return;
        }
        LauncherLog.event("mod", "MOD update after the server update failed (" + code + "): " + clip(detail, 600)
            + "; the MOD screen offers it again");
        render();
    }

    /** Server updates finished with this launcher, counted in "setup" (ModRefresh.outdated). */
    private static final String RUNTIME_UPDATES = "runtimeUpdates";
    /** In "client-mods": a server update finished and its MOD update was not decided yet (kept across restarts). */
    private static final String MOD_REFRESH_DUE = "refreshDue";

    private boolean modRefreshDue() {
        return getSharedPreferences("client-mods", MODE_PRIVATE).getBoolean(MOD_REFRESH_DUE, false);
    }

    private void setModRefreshDue(boolean due, String why) {
        SharedPreferences prefs = getSharedPreferences("client-mods", MODE_PRIVATE);
        if (prefs.getBoolean(MOD_REFRESH_DUE, false) == due) return;
        prefs.edit().putBoolean(MOD_REFRESH_DUE, due).apply();
        LauncherLog.event("mod", "MOD update after the server update " + (due ? "due" : "settled") + ": " + why);
    }

    /** Whether the selected game's applied MODs are older than the MOD files the server has now (ModRefresh). */
    private boolean modsOutdated(ModSelection.Applied applied) {
        if (applied == null || applied.mods.isEmpty()) return false;
        String gamePackage = clientPackage(selectedRegion());
        SharedPreferences state = getSharedPreferences("gate-mod-state", MODE_PRIVATE);
        String recorded = state.getString(gamePackage + ".modFingerprint", null);
        int recordedUpdates = state.getInt(gamePackage + ".modUpdates", -1);
        int updatesNow = getSharedPreferences("setup", MODE_PRIVATE).getInt(RUNTIME_UPDATES, 0);
        String current = ModRefresh.fingerprint(modCatalog(), applied.mods);
        boolean outdated = ModRefresh.showUpdate(applied, ModRefresh.outdated(recorded, current, recordedUpdates, updatesNow));
        LogDetail.changed("mod", "mods-outdated", outdated + "|" + recorded + "|" + current + "|" + recordedUpdates + "|" + updatesNow,
            "MODs in the game " + (outdated ? "are OLDER than the MOD files now" : "match the MOD files (or it cannot be told)")
                + ": applied content " + (recorded == null ? "unknown (recorded after " + recordedUpdates + " server updates)" : recorded)
                + ", now " + (current == null ? "unknown" : current) + ", server updates " + updatesNow);
        return outdated;
    }

    /** What the MOD update a server update left due should do now. */
    private ModRefresh.Decision modRefreshDecision() {
        ModRefresh.State state = new ModRefresh.State();
        state.due = modRefreshDue();
        state.visible = visible;
        state.gameInstalled = installed(clientPackage(selectedRegion()));
        state.listRead = modListState == ModListState.READ;
        state.listFailed = modListState == ModListState.FAILED;
        state.needsUpdate = state.due && state.listRead && modsOutdated(appliedMods());
        state.otherWork = modWait() != ModFlow.Wait.NONE || startDeadline != 0 || playStep != 0 || updatePhase != Phase.IDLE
            || unBusy != 0;
        state.gameRunning = GameProxyVpnService.isConnected();
        state.shizuku = ShizukuState.of(installed(Dependencies.Kind.SHIZUKU.packageName), shizukuChecking, shizukuRunning,
            shizukuUnauthorized);
        state.shizukuAsked = modRefreshShizukuAsked;
        ModRefresh.Decision decision = ModRefresh.decide(state);
        if (state.due) {
            LogDetail.changed("mod", "mod-refresh", decision + "|" + state.listRead + "|" + state.needsUpdate + "|" + state.otherWork
                    + "|" + state.gameRunning + "|" + state.shizuku + "|" + state.visible,
                "MOD update after the server update: " + decision + " (list " + modListState + ", older " + state.needsUpdate
                    + ", other work " + state.otherWork + busyFlags() + ", game connected " + state.gameRunning + ", Shizuku "
                    + state.shizuku + (state.shizukuAsked ? " (asked)" : "") + ", in front " + state.visible + ")");
        }
        return decision;
    }

    /**
     * After a server update: applies the MODs that are on again by itself when their content changed, the game is closed
     * and Shizuku runs. Shizuku not running: one short warning, and nothing more (no wait, no later retry); the MOD screen
     * keeps "Update MODs". Called on the update's end, on each service check and on the MOD list's and Shizuku's answers;
     * nothing happens while nothing is due.
     */
    private void maybeRefreshMods() {
        if (destroyed) return;
        if (playAfterMods && !modBusy && SystemClock.elapsedRealtime() - playAfterModsAt > ModRefresh.PLAY_WINDOW_MS) {
            resumePlayAfterMods("waited too long for the MOD update");
        }
        if (!modRefreshDue()) {
            if (playAfterMods && !modBusy) resumePlayAfterMods("no MOD update is due");
            return;
        }
        ModRefresh.Decision decision = modRefreshDecision();
        switch (decision) {
            case WAIT:
                if (modListState == ModListState.IDLE) readModList();
                return;
            case CHECK_SHIZUKU:
                modRefreshShizukuAsked = true;
                checkShizuku();
                return;
            case APPLY: {
                setModRefreshDue(false, "applying the MODs again");
                List<String> on = modsOn(clientPackage(selectedRegion()));
                boolean sent = on != null && !on.isEmpty() && runTermuxMods(new ModSelection(on), true);
                if (!sent && playAfterMods) resumePlayAfterMods("the MOD update could not start");
                if (!sent) render();
                return;
            }
            case WARN:
                setModRefreshDue(false, "Shizuku is not running; warned once, the MOD screen keeps \"Update MODs\"");
                // A toast, not a screen line: it is seen even when a waiting PLAY opens the game right after.
                Toast.makeText(this, R.string.mods_not_updated_shizuku, Toast.LENGTH_LONG).show();
                if (playAfterMods) resumePlayAfterMods("no MOD update runs (Shizuku is not running)");
                else render();
                return;
            default:
                setModRefreshDue(false, decision == ModRefresh.Decision.SKIP ? "the game is connected; the MOD screen keeps "
                    + "\"Update MODs\"" : "nothing to update");
                if (playAfterMods) resumePlayAfterMods("no MOD update runs");
                else if (decision == ModRefresh.Decision.SKIP) render();
        }
    }

    /** A PLAY whose server update just ended: true when the game waits for the MOD update (ModRefresh.holdsPlay). */
    private boolean holdPlayForMods() {
        if (!modRefreshDue()) return false;
        ModRefresh.Decision decision = modRefreshDecision();
        if (!ModRefresh.holdsPlay(decision)) return false;
        playAfterMods = true;
        playAfterModsAt = SystemClock.elapsedRealtime();
        LauncherLog.event("play", "Server is up after the update PLAY asked for; the game opens once the MODs are updated ("
            + decision + ")");
        render();
        return true;
    }

    /** The MOD update a PLAY waited for ended (or none runs): the game opens if the player is still here (ModRefresh.playAfter). */
    private void resumePlayAfterMods(String why) {
        if (!playAfterMods || destroyed) return;
        boolean play = ModRefresh.playAfter(true, visible, playStep != 0, playAfterModsAt, SystemClock.elapsedRealtime());
        playAfterMods = false;
        LauncherLog.event("play", "PLAY waited for the MOD update (" + why + "): " + (play ? "opening the game"
            : "the game is not opened (visible=" + visible + ", play step " + playStep + ")"));
        if (play) togglePlay();
        else render();
    }

    /** The MOD command a PLAY waited for ended with no answer: its error says what to do, and the game does not open. */
    private void dropPlayAfterMods(String why) {
        if (!playAfterMods) return;
        playAfterMods = false;
        LauncherLog.event("play", "PLAY waited for the MOD update, but " + why + ": the game is not opened");
    }

    /**
     * Keeps the screen on while a MOD command runs. Building MODs takes minutes; with the screen timing out after 30 s the
     * phone sleeps, and phones that pause or close background apps on a dark screen (MIUI, ColorOS, One UI) stall or end
     * Termux's build, whose answer then never comes. Only the launcher's own window, and only while it shows.
     */
    private void keepScreenOnWhileModRuns() {
        if (modBusy == keepingScreenOn) return;
        keepingScreenOn = modBusy;
        if (modBusy) getWindow().addFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        else getWindow().clearFlags(android.view.WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        LauncherLog.event("mod", "screen kept on while the MOD command runs: " + modBusy);
    }

    /**
     * Puts back the MOD state saved before a MOD command that never reached Termux, or that stopped before it changed the
     * game's files (none saved: removes it).
     */
    private void restoreModState(String gamePackage, String previous, String why) {
        SharedPreferences.Editor edit = getSharedPreferences("gate-mod-state", MODE_PRIVATE).edit();
        if (previous == null) edit.remove(gamePackage);
        else edit.putString(gamePackage, previous);
        boolean saved = edit.commit();
        TermuxResultReceiver.clear(this, MOD_RESULT_ACTION);
        LauncherLog.event("mod", why + "; MOD state put back to " + (previous == null ? "none"
            : ModSelection.PENDING.equals(previous) ? "pending" : "the applied one") + (saved ? "" : " (SAVE FAILED)"));
    }

    private void openAppSettings(String packageName) {
        Intent settings = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:" + packageName));
        openSafely(settings);
    }

    /**
     * Opens a system or app screen. Some phones (Android Go, work profiles, vendor builds) leave a screen out or block
     * it: then Android's main Settings opens instead, and failing that the user is told to open it themselves. Never
     * crashes the launcher.
     */
    private boolean openSafely(Intent intent) {
        try {
            startActivity(intent);
            return true;
        } catch (ActivityNotFoundException | SecurityException error) {
            record("Cannot open " + intent.getAction() + ": " + error.getClass().getSimpleName());
            logThrowable("ui", "Cannot open " + intent.getAction(), error);
        }
        try {
            if (!Settings.ACTION_SETTINGS.equals(intent.getAction())) startActivity(new Intent(Settings.ACTION_SETTINGS));
        } catch (ActivityNotFoundException | SecurityException ignored) {
            // Nothing to open: the message below is all that can be done.
            logThrowable("ui", "Cannot open Android settings either", ignored);
        }
        Toast.makeText(this, R.string.fix_open_failed, Toast.LENGTH_LONG).show();
        return false;
    }

    private void launchShizuku() {
        Intent launch = getPackageManager().getLaunchIntentForPackage(Dependencies.Kind.SHIZUKU.packageName);
        if (launch == null) {
            // Installed but with no home-screen entry (hidden or disabled): its app page is where it can be turned on.
            openAppSettings(Dependencies.Kind.SHIZUKU.packageName);
            return;
        }
        shizukuRecheck = true;
        openSafely(launch);
    }

    /**
     * Adds the one button that fixes the current error, if the user can fix it, under its message. A new error enters
     * with a short shake and the button rises in; re-renders of the same error stay still.
     */
    private void addErrorFix(LinearLayout parent, TextView message) {
        // On the MOD screen the button that applies them is already there, and so is the setup's install button.
        ErrorHints.Fix fix = errorText == null || errorText != errorFixText || errorFix == ErrorHints.Fix.MODS && screen == Screen.MOD
            // A fix that must come before applying again is the MOD screen's main button itself (or the setup step before it).
            || screen == Screen.MOD && ModFlow.fixLeads(errorFix)
            || errorFix == ErrorHints.Fix.SERVER_ADDRESS && screen == Screen.REGION
            || errorFix == ErrorHints.Fix.EXPORT_LOGS && screen == Screen.EXPORT
            // The setup's failed-install screen has its own Export Logs button.
            || errorFix == ErrorHints.Fix.EXPORT_LOGS && screen == Screen.MAIN && fullScreenWizard && setupFailed
            || errorFix == ErrorHints.Fix.INSTALL_AGAIN && screen == Screen.MAIN && fullScreenWizard ? ErrorHints.Fix.NONE : errorFix;
        View button = null;
        if (errorText != null && errorText == errorFixText && errorReport != null) {
            String report = errorReport;
            message.setOnLongClickListener(view -> {
                ((ClipboardManager) getSystemService(CLIPBOARD_SERVICE)).setPrimaryClip(ClipData.newPlainText("Infinite Loop error", report));
                Toast.makeText(this, R.string.error_copied, Toast.LENGTH_SHORT).show();
                return true;
            });
        }
        if (fix != ErrorHints.Fix.NONE) {
            button = w.small(getString(fixLabel(fix)), () -> runFix(fix));
            LinearLayout.LayoutParams params = w.params(Widgets.WRAP, Widgets.WRAP, 0, 12);
            parent.addView(button, params);
        }
        if (errorText != null && errorText == errorFixText && "DEPENDENCY".equals(lastErrorCode) && dependencyManualUrl != null) {
            String url = dependencyManualUrl;
            Button browser = w.link(getString(R.string.download_in_browser, dependencyManualTitle),
                () -> openDependencyInBrowser(url));
            parent.addView(browser, w.params(Widgets.WRAP, Widgets.WRAP, 4, 0));
        }
        // By identity: reportError keeps the shown string when the same failure comes again (an automatic retry), so
        // only a new failure shakes and is announced, never a re-render or a repeat.
        if (errorText == null || errorText == errorAnimated) return;
        errorAnimated = errorText;
        // TalkBack users hear a new error once, like sighted users see it shake once.
        String announced = errorText;
        message.post(() -> message.announceForAccessibility(announced));
        if (!UiKit.animationsEnabled(this)) return;
        float shake = w.dp(6);
        message.setTranslationX(shake);
        message.animate().translationX(0f).setDuration(420)
            .setInterpolator(new android.view.animation.OvershootInterpolator(6f)).start();
        if (button != null) {
            button.setAlpha(0f);
            button.setTranslationY(w.dp(8));
            button.animate().alpha(1f).translationY(0f).setStartDelay(140).setDuration(220)
                .setInterpolator(new android.view.animation.DecelerateInterpolator()).start();
        }
    }

    /**
     * The server went away under a running game (the relay stopped answering). The usual cause is Android closing
     * Termux in the background to save battery, so while Termux is still limited this says so once, with the one
     * setting that stops it. After a refusal, or once Termux may run in the background, it is not brought up again.
     */
    private void explainServerDrop(SharedPreferences setupState) {
        if (errorFix == ErrorHints.Fix.TERMUX_BATTERY && errorText != null && errorText == errorFixText
                && !TermuxBattery.limited(this)) {
            errorText = null;
            render();
        }
        SharedPreferences drop = getSharedPreferences(GameProxyVpnService.DROP_PREFS, MODE_PRIVATE);
        if (!drop.getBoolean(GameProxyVpnService.DROPPED_KEY, false)) return;
        drop.edit().remove(GameProxyVpnService.DROPPED_KEY).apply();
        if (setupState.getBoolean("batteryAsked", false) || !TermuxBattery.limited(this)) return;
        reportError("SERVER_DROPPED", "The server stopped answering while the game ran; Termux is limited in the background.");
    }

    private static int fixLabel(ErrorHints.Fix fix) {
        switch (fix) {
            case ALLOW_TERMUX: return R.string.fix_allow;
            case TERMUX_SETTINGS: return R.string.fix_termux_settings;
            case OPEN_TERMUX: return R.string.fix_open_termux;
            case UPGRADE_TERMUX: return R.string.fix_upgrade_termux;
            case OPEN_SHIZUKU: return R.string.fix_open_shizuku;
            case STORAGE: return R.string.fix_storage;
            case VPN_SETTINGS: return R.string.fix_vpn_settings;
            case TERMUX_BATTERY: return R.string.fix_termux_battery;
            case RESTART_SERVER: return R.string.fix_restart_server;
            case START_SERVER: return R.string.start_server;
            case MODS: return R.string.fix_open_mods;
            case SERVER_ADDRESS: return R.string.fix_server_address;
            case SETUP: return R.string.fix_setup;
            case GET_GAME: return R.string.home_get_game;
            case UPDATE_SERVER: return R.string.update_action;
            case REPLACE_TERMUX: case REPLACE_SHIZUKU: return R.string.fix_replace_app;
            case INSTALL_AGAIN: return R.string.ex_retry;
            default: return R.string.export_logs;
        }
    }

    private void runFix(ErrorHints.Fix fix) {
        try {
            switch (fix) {
                case ALLOW_TERMUX: requestTermuxPermissionWithFallback(); break;
                case TERMUX_SETTINGS: openAppSettings(TERMUX_PACKAGE); break;
                case UPGRADE_TERMUX:
                    ((ClipboardManager) getSystemService(CLIPBOARD_SERVICE))
                        .setPrimaryClip(ClipData.newPlainText("Termux command", ErrorHints.TERMUX_UPGRADE_COMMAND));
                    Toast.makeText(this, R.string.copied_paste, Toast.LENGTH_LONG).show();
                    // fall through: the copied command is pasted in Termux
                case OPEN_TERMUX: {
                    Intent termux = getPackageManager().getLaunchIntentForPackage(TERMUX_PACKAGE);
                    if (termux == null) throw new ActivityNotFoundException(TERMUX_PACKAGE);
                    startActivity(termux);
                    break;
                }
                case OPEN_SHIZUKU:
                    if (installed(Dependencies.Kind.SHIZUKU.packageName)) launchShizuku();
                    else installDependency(Dependencies.Kind.SHIZUKU);
                    break;
                case STORAGE: startActivity(new Intent(Settings.ACTION_INTERNAL_STORAGE_SETTINGS)); break;
                case VPN_SETTINGS: startActivity(new Intent(Settings.ACTION_VPN_SETTINGS)); break;
                case TERMUX_BATTERY:
                    // Asked once: a "Deny" there is the answer, and this is not offered again.
                    getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("batteryAsked", true).apply();
                    try {
                        startActivity(TermuxBattery.request());
                    } catch (ActivityNotFoundException missing) {
                        startActivity(TermuxBattery.settings());
                    }
                    break;
                case EXPORT_LOGS: go(Screen.EXPORT); break;
                case RESTART_SERVER:
                    // Only the relay error is fixed by "restart, then play"; an account error just needs the server back.
                    restartServer(ErrorHints.messageFor(lastErrorCode, lastErrorDetail) == R.string.err_relay);
                    break;
                case GET_GAME: openGameDownload(); break;
                case UPDATE_SERVER:
                    // Installs the server again: the missing files, or a server new enough for the outbound proxy.
                    errorText = null;
                    requestRuntimeUpdateByUser();
                    render();
                    break;
                case START_SERVER:
                    errorText = null;
                    runTermuxStack(false);
                    render();
                    break;
                case REPLACE_TERMUX: case REPLACE_SHIZUKU: {
                    // Android asks before removing the old copy; the setup then offers the supported one.
                    String old = fix == ErrorHints.Fix.REPLACE_TERMUX ? TERMUX_PACKAGE : Dependencies.Kind.SHIZUKU.packageName;
                    errorText = null;
                    openSafely(new Intent(Intent.ACTION_DELETE, Uri.parse("package:" + old)));
                    render();
                    break;
                }
                case INSTALL_AGAIN: {
                    String target = InstallFailure.packageName(lastErrorDetail);
                    for (Dependencies.Kind kind : Dependencies.Kind.values()) {
                        if (!kind.packageName.equals(target)) continue;
                        errorText = null;
                        installDependency(kind);
                        break;
                    }
                    render();
                    break;
                }
                case MODS:
                    errorText = null;
                    go(Screen.MOD);
                    break;
                case SERVER_ADDRESS:
                    errorText = null;
                    go(Screen.REGION);
                    break;
                case SETUP:
                    // Back to the guided setup, even after "Skip setup": it shows the one step that is missing.
                    getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("setupSkipped", false).apply();
                    errorText = null;
                    // From the failed-install screen too: back to the step that installs, not the same failure again.
                    setupFailed = false;
                    backStack.clear();
                    screen = Screen.MAIN;
                    refreshWizard();
                    break;
                default: break;
            }
        } catch (ActivityNotFoundException | SecurityException error) {
            record("Fix " + fix + " could not open: " + error.getClass().getSimpleName());
            logThrowable("ui", "Fix " + fix + " could not open", error);
            Toast.makeText(this, R.string.fix_open_failed, Toast.LENGTH_LONG).show();
        }
    }

    private void requestTermuxPermissionWithFallback() {
        // Remembered across restarts: once Android stops showing the dialog ("Don't ask again"), a request would return
        // at once with nothing on screen, so the tap goes straight to the app's permission settings instead.
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        boolean termux = installed(TERMUX_PACKAGE);
        boolean defined = termux && termuxDefinesRunPermission();
        ErrorHints.PermissionStep step = ErrorHints.termuxPermissionStep(termux, defined,
            setup.getBoolean("termuxPermissionRequested", false), shouldShowRequestPermissionRationale(TERMUX_RUN_PERMISSION));
        LauncherLog.event("perm", "Termux permission tap: " + step + " (Termux " + (termux ? "installed" : "missing")
            + ", permission " + (defined ? "defined" : "not defined") + ")");
        if (step == ErrorHints.PermissionStep.UNSUPPORTED_TERMUX) {
            reportError("TERMUX_UNSUPPORTED", "The installed Termux does not define " + TERMUX_RUN_PERMISSION);
            return;
        }
        if (step == ErrorHints.PermissionStep.OPEN_SETTINGS) {
            Toast.makeText(this, R.string.termux_permission_settings, Toast.LENGTH_LONG).show();
            openAppSettings(getPackageName());
            return;
        }
        setup.edit().putBoolean("termuxPermissionRequested", true).apply();
        requestPermissions(new String[] {TERMUX_RUN_PERMISSION}, WIZARD_PERMISSION_REQUEST);
    }

    /**
     * Right after the Termux install this launcher started, opens Android's "Allow Termux control" question by itself
     * instead of waiting for a tap on the wizard's button (see SetupFlow.askTermuxPermissionByItself). Once only: the
     * mark is dropped before asking, so a refusal or a rotation never brings the question back by itself.
     */
    private void askTermuxPermissionIfJustInstalled(String trigger) {
        if (destroyed) return;
        SharedPreferences setup = getSharedPreferences("setup", MODE_PRIVATE);
        long startedAt = setup.getLong("termuxInstallStartedAt", 0);
        if (startedAt == 0) return;
        boolean wizardShown = screen == Screen.MAIN && fullScreenWizard && !setupFinished && !setupFailed;
        boolean inFront = visible && hasWindowFocus();
        long now = System.currentTimeMillis();
        boolean ask = SetupFlow.askTermuxPermissionByItself(wizardStep, wizardShown, inFront,
            setup.getBoolean("termuxPermissionRequested", false), startedAt, now);
        if (!ask) {
            // Past the window, or the question was already asked: the mark has done its job.
            if (now < startedAt || now - startedAt > SetupFlow.AUTO_ALLOW_WINDOW_MS || setup.getBoolean("termuxPermissionRequested", false)
                    || checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED) {
                setup.edit().remove("termuxInstallStartedAt").apply();
                LauncherLog.event("perm", "Termux permission not asked by itself (" + trigger + "): install mark dropped");
            }
            return;
        }
        setup.edit().remove("termuxInstallStartedAt").apply();
        LauncherLog.event("perm", "Termux installed by the launcher " + seconds(now - startedAt)
            + " ago; asking for Termux control by itself (" + trigger + ")");
        requestTermuxPermissionWithFallback();
    }

    /** Old store builds of Termux do not define the command permission at all, so it can never be granted. */
    private boolean termuxDefinesRunPermission() {
        try {
            getPackageManager().getPermissionInfo(TERMUX_RUN_PERMISSION, 0);
            return true;
        } catch (PackageManager.NameNotFoundException missing) {
            return false;
        }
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
            if (screen == Screen.MOD || screen == Screen.UNINSTALL) render();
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
            if (startForegroundService(command) == null) {
                logDispatch(SHIZUKU_ACTION, command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS"), false,
                    "startForegroundService returned null");
                return;
            }
            logDispatch(SHIZUKU_ACTION, command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS"), true, null);
            armTimer("shizuku");
            shizukuChecking = true;
            shizukuCheckedAt = SystemClock.elapsedRealtime();
            shizukuOperationId = operationId;
            shizukuRunning = null;
            ui.postDelayed(() -> {
                if (shizukuChecking && shizukuOperationId == operationId) {
                    shizukuNoAnswers++;
                    LauncherLog.event("timer", "Shizuku check got no answer after " + timerAge("shizuku") + " (" + shizukuNoAnswers
                        + " in a row; a late answer to it is still used)");
                    shizukuChecking = false;
                    shizukuRunning = null;
                    if (screen == Screen.MOD || screen == Screen.UNINSTALL) render();
                }
            }, SHIZUKU_CHECK_TIMEOUT_MS);
            if (screen == Screen.MOD || screen == Screen.UNINSTALL) render();
        } catch (RuntimeException ignored) {
            // Not being able to ask is not an error: the MOD button still reports a stopped Shizuku when it is pressed.
            logThrowable("termux", "Shizuku check not sent", ignored);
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
                logDispatch(UNINSTALL_ACTION, new String[] {"-c", script, "uninstall-step-" + step}, false,
                    "startForegroundService returned null");
                reportError("TERMUX_SERVICE", "Termux service not found");
                return false;
            }
            logDispatch(UNINSTALL_ACTION, new String[] {"-c", script, "uninstall-step-" + step}, true, null);
            return true;
        } catch (SecurityException | IllegalStateException exception) {
            logThrowable("termux", "Uninstall step " + step + " not sent", exception);
            reportError("TERMUX_START_BLOCKED", ErrorHints.describe(exception));
            return false;
        }
    }

    /**
     * Deleting the server's files under a running server or a MOD operation would pull them from processes still using
     * them, so the button waits until the row above it (Stop the server) is done and nothing else is running.
     */
    private boolean serverDataDeletable() {
        return unBusy == 0 && updatePhase == Phase.IDLE && onlineServices == 0 && startDeadline == 0 && !modBusy
            && !maintenanceRequested && !accountChanging && !accountDeleting;
    }

    /**
     * "Restore MODs" runs in the server's files: deleting them first leaves the MODs in the game until it is reinstalled. While
     * the restore is still to be done, the one question says so and its button reads "Delete anyway".
     */
    private void confirmDeleteServerData() {
        boolean restoreFirst = UninstallState.restoreFirst(restoreModsState());
        if (restoreFirst) LauncherLog.event("uninstall", "Delete server data tapped before Restore MODs: the question says the MODs stay in the game");
        String body = getString(R.string.un_confirm_body);
        if (restoreFirst) body = getString(R.string.un_confirm_mods_left) + "\n\n" + body;
        showDialog(getString(R.string.un_confirm_title), body, getString(restoreFirst ? R.string.un_delete_anyway : R.string.un_delete),
            this::deleteServerData, true, true);
    }

    private void deleteServerData() {
        if (!serverDataDeletable()) return;
        errorText = null;
        String script = "command -v flock >/dev/null || pkg install -y util-linux || exit $?; "
            + "mkdir -p -- \"$HOME/.cache\" && exec 8>\"$HOME/.cache/infinite-loop-runtime.lock\" || exit $?; "
            + "flock -n 8 || { echo 'Another runtime operation is active.' >&2; exit 1; }; "
            // A MOD change uses these files: it holds this lock for as long as it runs (setup.sh mod_operation_lock). Emptied
            // once held: this step does not record itself, so no MOD command takes it for an ended run's.
            + "exec 6>>\"$HOME/.cache/infinite-loop-mod.lock\" || exit $?; "
            + "flock -n 6 || { echo 'Another MOD operation is active.' >&2; exit 1; }; : > \"$HOME/.cache/infinite-loop-mod.lock\"; "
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
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit().putInt(BUSY_UNINSTALL + ".step", 3).apply();
            armBusyDeadline(BUSY_UNINSTALL, BusyDeadline.UNINSTALL_MS);
            record("Server data deletion requested");
            render();
        }
    }

    private void deleteSharedFiles() {
        // MOD staging lives in this folder: never delete it under a MOD operation.
        if (unBusy != 0 || modBusy) return;
        errorText = null;
        String script = UninstallState.sharedFilesScript(UninstallState.SHARED_FOLDER);
        if (termuxScript(script, 4)) {
            unBusy = 4;
            getSharedPreferences(BUSY_DEADLINES, MODE_PRIVATE).edit().putInt(BUSY_UNINSTALL + ".step", 4).apply();
            armBusyDeadline(BUSY_UNINSTALL, BusyDeadline.UNINSTALL_MS);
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
        try {
            logTermuxResult(intent);
        } catch (RuntimeException error) {
            logThrowable("termux", "Answer could not be noted", error);
        }
        if (STACK_START_ACTION.equals(intent.getAction())) {
            if (!RuntimeState.startEndedDuringStartup(startDeadline != 0, stopping)) {
                ignoredResult(STACK_START_ACTION, "the start command ended while no start was awaited (startDeadline="
                    + deadline(startDeadline, SystemClock.elapsedRealtime()) + " stopping=" + stopping + ")");
            }
            if (RuntimeState.startEndedDuringStartup(startDeadline != 0, stopping)) {
                Bundle ended = intent.getBundleExtra("result");
                serverFlow = LogFlow.end(serverFlow, "the start command ended before every service was ready (exit "
                    + (ended == null ? "unknown" : String.valueOf(ended.getInt("exitCode", -1))) + ")");
                startDeadline = 0;
                lastTimedOut = true;
                restartStackAfterStop = false;
                playStep = 0;
                // The last lines setup.sh printed say why it stopped ("Port 8080 is already in use."), which picks the hint.
                Bundle result = intent.getBundleExtra("result");
                String detail = result == null ? "" : LogRedaction.text(lastLines(termuxOutput(result), 3));
                reportError("SERVER_START_FAILED", detail.isEmpty() ? getString(R.string.st_failed) : detail);
                checkServices();
            }
            return;
        }
        if (RUNTIME_STATE_ACTION.equals(intent.getAction())) {
            Bundle result = intent.getBundleExtra("result");
            RuntimeState previous = runtimeState;
            if (result != null && result.getInt("exitCode", -1) == 0) {
                runtimeState = RuntimeState.read(result.getString("stdout", ""));
                if (visible && (previous.mode != runtimeState.mode
                        || !java.util.Objects.equals(previous.address, runtimeState.address))) {
                    refreshServerButton();
                    // A start or stop waiting on this state finishes now instead of at the next port check.
                    if (startDeadline != 0) checkServices();
                }
            }
            if (serviceUp[0] && !accountChanging && (runtimeState.mode == RuntimeState.Mode.RECOVERY
                || maintenanceRequested && runtimeState.mode == RuntimeState.Mode.MAINTENANCE))
                runAccountMaintenance();
            return;
        }
        if (ACCOUNT_CREATE_ACTION.equals(intent.getAction())) {
            finishAccountCreate();
            Bundle result = intent.getBundleExtra("result");
            int code = result == null ? -1 : result.getInt("exitCode", -1);
            accountFlow = LogFlow.end(accountFlow, code == 0 ? "created" : code == 3 ? "refused: the name is taken" : "failed: exit " + code);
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
            boolean answered = false;
            try {
                org.json.JSONObject status = new org.json.JSONObject(output);
                termuxStatusReady = true;
                answered = true;
                termuxStatusAt = SystemClock.elapsedRealtime();
                runtimeStatusInstalled = status.getBoolean("installed");
                if (!status.optBoolean("verified", true))
                    LauncherLog.event("termux", "Status: the server check ran out of time; the installed release still counts as installed");
                SharedPreferences.Editor setup = getSharedPreferences("setup", MODE_PRIVATE).edit();
                setup.putBoolean("termuxReady", true).putLong("termuxReadyInstall", termuxInstallTime())
                    .putBoolean("runtimeInstalled", runtimeStatusInstalled);
                // A runtime that is back (or a status that still finds one) means the delete step no longer holds.
                if (runtimeStatusInstalled) setup.remove("serverDataDeleted");
                String version = status.optString("version");
                if (runtimeStatusInstalled && !version.isEmpty())
                    setup.putString("runtimeVersion", version);
                else if (!runtimeStatusInstalled) setup.remove("runtimeVersion");
                String revision = status.optString("serverRevision", "");
                if (runtimeStatusInstalled && revision.matches("[0-9a-f]{40}")) setup.putString("serverRevision", revision);
                else setup.remove("serverRevision");
                setup.apply();
            } catch (org.json.JSONException ignored) {
                LauncherLog.event("termux", "Status answer is not the expected JSON (" + (result == null ? "no result" : "exit "
                    + result.getInt("exitCode", -1) + ", " + output.length() + " chars") + "): " + ignored.getClass().getSimpleName());
            }
            LauncherLog.event("termux", "Status: answered=" + answered + " installed=" + runtimeStatusInstalled
                + " wasAssumed=" + termuxStatusAssumed + " installAfterStatus=" + installAfterStatus
                + " installWhenTermuxAnswers=" + installWhenTermuxAnswers + " setupFailed=" + setupFailed);
            // Termux answered, but not with the status: its setup is gone (its data was cleared, say), so the steps show again.
            if (!answered && termuxStatusAssumed && result != null) termuxStatusReady = runtimeStatusInstalled = false;
            if (result != null) termuxStatusAssumed = false;
            if (installAfterStatus) {
                installAfterStatus = false;
                ui.removeCallbacks(bootstrapCheckTimeout);
                if (!termuxStatusReady) errorText = getString(R.string.err_bootstrap_not_run);
                else if (!runtimeStatusInstalled) {
                    setupFailed = false;
                    errorText = null;
                    requestRuntimeUpdate();
                }
                installWhenTermuxAnswers = false;
            } else if (installWhenTermuxAnswers) {
                installWhenTermuxAnswers = false;
                ui.removeCallbacks(pasteReturnTimeout);
                if (answered && !runtimeStatusInstalled && !setupFailed) {
                    record("Termux answered after the pasted command; starting the server install");
                    errorText = null;
                    requestRuntimeUpdate();
                }
            }
            refreshWizard();
            return;
        }
        if (UPDATE_STATUS_ACTION.equals(intent.getAction())) {
            if (updatePhase != Phase.INSTALLING || !runtimeUpdate.operation().equals(intent.getStringExtra("operation"))) {
                ignoredResult(UPDATE_STATUS_ACTION, "phase=" + updatePhase + ", operation "
                    + (runtimeUpdate.operation().equals(intent.getStringExtra("operation")) ? "matches" : "is another update's"));
                return;
            }
            Bundle result = intent.getBundleExtra("result");
            UpdateStatus status = UpdateStatus.parse(result == null ? "" : result.getString("stdout", ""));
            updateMissingAnswers = status.journalMissing ? updateMissingAnswers + 1 : 0;
            if (status.journalMissing) {
                // Termux was closed in the update's first second, or never ran it: no journal, no process, no lock. Such an
                // update never answers, so the wait ends now with "Try again" instead of after the whole timeout.
                long since = SystemClock.elapsedRealtime() - updateStartedAt;
                if (UpdateStatus.neverStarted(updateMissingAnswers, since)) {
                    LauncherLog.event("update", "No journal and no process of the update " + seconds(since) + " after it was sent ("
                        + updateMissingAnswers + " answers in a row): it never started in Termux");
                    finishRuntimeUpdate(false, UpdateStatus.NEVER_STARTED);
                }
            } else if (status.awaitsTermuxResult()) {
                // The script writes "finished" before its cleanup ends, so Termux's result, with the whole output, usually
                // follows within seconds: wait for it, and fall back to the journal's own reason only if it never comes.
                if (updateExitDetail == null) {
                    updateExitDetail = status.failureDetail();
                    updateExitSeenAt = SystemClock.elapsedRealtime();
                    LauncherLog.event("update", "Journal says the update failed (" + clip(updateExitDetail, 200)
                        + "); waiting up to " + seconds(UpdateStatus.RESULT_GRACE_MS) + " for Termux's result");
                }
            } else if (status.result != null) {
                finishRuntimeUpdate(status.result.equals("0"), status.failureDetail());
            } else if (status.step != null && LogFolder.progressFromStatus(savedLogFolder() != null, logFolderReadable)) {
                showUpdateProgress(status.step, status.phases);
            }
            return;
        }
        if (UPDATE_ACTION.equals(intent.getAction()) && updatePhase == Phase.INSTALLING
                && !UpdateStatus.belongsTo(runtimeUpdate.operation(), intent.getStringExtra("operation"))) {
            // A late result of an update that already ended (by the journal's grace timeout, say) before "Try again".
            ignoredResult(UPDATE_ACTION, "it is from another update (operation " + LogDetail.prefix(intent.getStringExtra("operation"))
                + ", running " + LogDetail.prefix(runtimeUpdate.operation()) + ")");
            intent.setAction(null);
            intent.removeExtra("result");
            return;
        }
        if (UPDATE_ACTION.equals(intent.getAction()) && updatePhase == Phase.INSTALLING) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK;
            if (result != null && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK && result.getInt("exitCode", -1) >= 0) {
                getSharedPreferences("setup", MODE_PRIVATE).edit().putBoolean("termuxReady", true)
                    .putLong("termuxReadyInstall", termuxInstallTime()).apply();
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
            if (!collectingClientLog) ignoredResult("jp.cradle.link.CLIENT_LOG_RESULT", "the export no longer waits for it");
            if (collectingClientLog) {
                freshClientLog = success;
                finishClientLog(success ? "Client log collected" : "Client log failed: " + detail.replace("\n", " "));
            }
            intent.removeExtra("result");
            return;
        }
        if (MOD_LIST_ACTION.equals(intent.getAction())) {
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            intent.removeExtra("result");
            if (intent.getLongExtra("operationId", 0) != modListOperation) {
                ignoredResult(MOD_LIST_ACTION, "answer to an older MOD list request");
                return;
            }
            String output = result == null ? "" : result.getString("stdout", "");
            ModCatalog read = result != null && result.getInt("exitCode", -1) == 0 ? ModCatalog.parse(output) : null;
            if (read == null) {
                // The whole output, not termuxOutput's last 600 characters: an older server's usage line must stay in it.
                String detail = result == null ? "Termux returned no result"
                    : (output + "\n" + result.getString("stderr", "")).trim();
                if (detail.length() > 2000) detail = detail.substring(detail.length() - 2000);
                if (detail.isEmpty() && result != null) detail = result.getString("errmsg", "exit " + result.getInt("exitCode", -1));
                modListFailed(detail);
                return;
            }
            modCatalog = read;
            modCatalogCacheRead = true;
            modListState = ModListState.READ;
            // Kept for the next run: the screen then shows the switches at once, and reads the list again meanwhile.
            boolean saved = getSharedPreferences("client-mods", MODE_PRIVATE).edit().putString("catalog", output)
                // The game server connection MOD's switch is gone (see ModSelection.leftoverConnection).
                .remove("gate").commit();
            LauncherLog.event("mod", "MOD list read in " + (SystemClock.elapsedRealtime() - modListAskedAt) + " ms: " + read.describe()
                + (saved ? "" : " (SAVE FAILED)"));
            if ("MOD_LIST".equals(lastErrorCode) && errorText != null) errorText = null;
            if (screen == Screen.MOD || screen == Screen.SETTINGS || screen == Screen.MAIN) render();
            maybeRefreshMods();
            return;
        }
        if (SHIZUKU_ACTION.equals(intent.getAction())) {
            // The latest check's answer is used even after the wait for it ended: it is the one that names the cause.
            if (!ShizukuState.useAnswer(intent.getLongExtra("operationId", 0), shizukuOperationId, modBusy)) {
                ignoredResult(SHIZUKU_ACTION, modBusy ? "a MOD command started since; its own answer decides"
                    : "answer to an older check");
                return;
            }
            boolean late = !shizukuChecking;
            intent.setAction(null);
            Bundle result = intent.getBundleExtra("result");
            shizukuChecking = false;
            String answer = null;
            if (result != null && result.getInt("exitCode", -1) == 0) {
                answer = result.getString("stdout", "").trim();
                shizukuRunning = answer.equals("running") ? Boolean.TRUE : answer.equals("stopped") ? Boolean.FALSE : null;
                shizukuUnauthorized = answer.equals("unknown");
            } else {
                shizukuRunning = null;
                shizukuUnauthorized = false;
            }
            boolean usable = shizukuRunning != null || shizukuUnauthorized;
            shizukuNoAnswers = usable ? 0 : late ? shizukuNoAnswers : shizukuNoAnswers + 1;
            timersArmed.remove("shizuku");
            ShizukuState seenState = ShizukuState.of(true, false, shizukuRunning, shizukuUnauthorized);
            LauncherLog.event("mod", "Shizuku check (rish -c id through Termux) answered "
                + (result == null ? "with no result" : "exit " + result.getInt("exitCode", -1) + ", \""
                    + (answer == null ? "" : clip(answer, 40)) + "\"")
                + (late ? " after the launcher stopped waiting" : "") + " in " + (SystemClock.elapsedRealtime() - shizukuCheckedAt) + " ms -> " + seenState
                + ", next step " + seenState.next(shizukuNoAnswers) + (usable ? "" : " (" + shizukuNoAnswers + " without an answer in a row)"));
            intent.removeExtra("result");
            // A MOD change that failed because Shizuku was stopped or refused Termux can run now: its error goes.
            if (Boolean.TRUE.equals(shizukuRunning)) clearRecoveredError(ErrorHints.Recovery.SHIZUKU_RUNNING);
            boolean ask = shizukuPrompt && !Boolean.TRUE.equals(shizukuRunning);
            shizukuPrompt = false;
            if (screen == Screen.MOD || screen == Screen.UNINSTALL) render();
            if (ask && screen == Screen.MOD && visible) showShizukuDialog();
            maybeRefreshMods();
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
            clearBusyDeadline(BUSY_UNINSTALL);
            if (success) {
                if (step == 3) {
                    getSharedPreferences("setup", MODE_PRIVATE).edit().remove("runtimeInstalled").remove("runtimeVersion").remove("serverRevision")
                        .putBoolean("serverDataDeleted", true).apply();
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
        if (CLIENT_CDN_PROGRESS_RESULT.equals(intent.getAction())) {
            handleClientCdnProgress(intent);
            return;
        }
        if (PRELOAD_COMPAT_RESULT.equals(intent.getAction())) {
            Bundle result = intent.getBundleExtra("result");
            String region = intent.getStringExtra("region");
            if (result != null && result.getInt("exitCode", -1) == 0
                    && termuxOutput(result).contains("Verified preload compatibility ")) {
                record(termuxOutput(result));
            } else if (region != null) {
                if (result != null) record(lastLines(termuxOutput(result), 3));
                setClientNotice(region, getString(R.string.client_cdn_apply_failed), true, false, ErrorHints.Fix.EXPORT_LOGS);
            }
            return;
        }
        if (CLIENT_CDN_APPLY_RESULT.equals(intent.getAction())) {
            intent.setAction(null);
            clientCdnJob = null;
            clientCdnProgress = null;
            ui.removeCallbacks(clientCdnProgressPoll);
            TermuxResultReceiver.clear(this, CLIENT_CDN_PROGRESS_RESULT);
            clientCdnApplying = null;
            clientCdnOperation = null;
            clientFilesLastCheck = false;
            clearBusyDeadline(BUSY_CLIENT_FILES);
            Bundle result = intent.getBundleExtra("result");
            String region = intent.getStringExtra("cdnRegion");
            String operation = intent.getStringExtra("cdnOperation");
            if (operation != null && region != null) {
                handleClientAuditResult(region, result);
                return;
            }
            String build = intent.getStringExtra("cdnBuild");
            String preparedPackage = intent.getStringExtra("cdnPackage");
            boolean success = result != null && result.getInt("exitCode", -1) == 0
                && result.getInt("err", Activity.RESULT_OK) == Activity.RESULT_OK
                && build != null && build.matches("[0-9]{1,10}")
                && clientPackage(selectedRegion()).equals(preparedPackage)
                && java.util.regex.Pattern.compile("(?m)^Verified official preload " + build
                    + "; game content (?:already applied|staged for its updater)\\.\\s*$")
                    .matcher(result.getString("stdout", "")).find();
            clientCdnFreshRegion = null;
            if (region != null) {
                if (success) {
                    String prefix = region + ".";
                    String matrixHash = clientCdnPrefs().getString(prefix + "matrixHash", "");
                    String version = clientCdnPrefs().getString(prefix + "applicationVersion", "");
                    preloadCompatibility = matrixHash.matches("[a-f0-9]{40}")
                        && result.getString("stdout", "").contains("CRADLE_COMPAT_PENDING " + matrixHash)
                        ? new PreloadCompatibility(region, version, build, matrixHash) : null;
                    record(getString(R.string.client_manage_preload_start) + " " + build);
                    requestPreparedPreloadLaunch(region);
                } else {
                    String detail = result == null ? "" : lastLines(termuxOutput(result), 3);
                    if (result != null) record("Client preload result " + result.getInt("exitCode", -1)
                        + "/" + result.getInt("err", Activity.RESULT_OK));
                    if (!detail.isEmpty()) record("Client preload: " + detail);
                    setClientNotice(region, getString(R.string.client_cdn_apply_failed), true, false, ErrorHints.Fix.EXPORT_LOGS);
                }
            }
            return;
        }
        if (MOD_ALIVE_ACTION.equals(intent.getAction())) {
            handleModAlive(intent);
            return;
        }
        if (!"jp.cradle.link.MOD_RESULT".equals(intent.getAction())) {
            if (intent.getAction() != null) ignoredResult(intent.getAction(), "nothing waits for it now (phase=" + updatePhase + ")");
            return;
        }
        intent.setAction(null);
        if (!modBusy) {
            // After the wait was ended as interrupted (ModLiveness), or delivered to a new screen: the answer still decides.
            LauncherLog.event("mod", "MOD answer came while no MOD command was shown as running (ended as interrupted, or a new "
                + "screen); it is used as usual");
        }
        modBusy = false;
        modAuto = false;
        clearBusyDeadline(BUSY_MOD);
        TermuxResultReceiver.clear(this, MOD_ALIVE_ACTION);
        ui.removeCallbacks(modLivenessCheck);
        // A chosen MOD may have gone from the phone (the command says so): the list is read again for the next try.
        wantModList();
        // The MOD update the launcher started by itself after a server update: a failure is not shown as an error (the
        // server update did succeed); the MOD screen offers "Update MODs" instead.
        boolean auto = intent.getBooleanExtra("modAuto", false);
        // A PLAY that waited for it carries on once this answer is handled, whatever it was (PLAY checks the MOD state).
        if (playAfterMods) ui.post(() -> resumePlayAfterMods("the MOD update ended"));
        boolean restoringResult = intent.getBooleanExtra("modRestoring", false);
        String modCommandPackage = intent.getStringExtra("modCommandPackage");
        // "Applied" on the MOD screen only for the game it shows (the region cannot change while a command runs).
        boolean forShownGame = modCommandPackage == null || modCommandPackage.equals(clientPackage(selectedRegion()));
        // After a failure the button retries the same change; a restore is retried from the uninstall screen.
        int retryLabel = auto ? R.string.mods_update : restoringResult ? R.string.apply_mods : R.string.ex_retry;
        Bundle result = intent.getBundleExtra("result");
        intent.removeExtra("result");
        if (result == null) {
            // Termux answered without saying how the command ended: the MOD state stays pending, as for no answer.
            modLabelRes = retryLabel;
            modFailed(auto, "TERMUX_NO_ANSWER", "MOD " + (restoringResult ? "restore" : "apply") + " answer had no result");
            return;
        }
        int exitCode = result.getInt("exitCode", -1);
        int errorCode = result.getInt("err", Activity.RESULT_OK);
        String stderr = lastLines(termuxOutput(result), 3);
        String errorMessage = result.getString("errmsg", "").trim();
        if (exitCode == 0 && errorCode == Activity.RESULT_OK) {
            String modCommandGateState = intent.getStringExtra("modCommandGateState");
            long modCommandVersion = intent.getLongExtra("modCommandVersion", -1);
            long modCommandInstallTime = intent.getLongExtra("modCommandInstallTime", -1);
            String modCommandMods = intent.getStringExtra("modCommandMods");
            String modCommandModIds = intent.getStringExtra("modCommandModIds");
            String modCommandFingerprint = intent.getStringExtra("modCommandFingerprint");
            int modCommandUpdates = intent.getIntExtra("modCommandUpdates", -1);
            android.content.pm.PackageInfo info = null;
            if (modCommandPackage != null) {
                try {
                    info = getPackageManager().getPackageInfo(modCommandPackage, 0);
                } catch (PackageManager.NameNotFoundException removed) {
                    info = null;
                }
            }
            ModFlow.Result outcome = ModFlow.result(modCommandGateState == null ? null : modCommandPackage, info != null,
                modCommandVersion, info == null ? -1 : info.getLongVersionCode(), modCommandInstallTime, info == null ? -1 : info.firstInstallTime);
            if (outcome == ModFlow.Result.GAME_REMOVED) {
                LauncherLog.event("mod", "Game " + modCommandPackage + " was removed while MODs applied");
                modLabelRes = R.string.apply_mods;
                modFailed(auto, "MOD_CLIENT", "The game was uninstalled while the MODs were changed");
                return;
            }
            if (outcome == ModFlow.Result.GAME_CHANGED) {
                LauncherLog.event("mod", "Game changed while MODs applied: version " + modCommandVersion + " -> "
                    + info.getLongVersionCode() + ", install time " + modCommandInstallTime + " -> " + info.firstInstallTime);
                modLabelRes = R.string.apply_mods;
                modFailed(auto, "MOD_STALE", "The game was updated or installed again while the MODs were changed");
                return;
            }
            boolean committed = false;
            if (outcome == ModFlow.Result.RECORD) {
                SharedPreferences.Editor applied = getSharedPreferences("gate-mod-state", MODE_PRIVATE).edit()
                    .putString(modCommandPackage, modCommandGateState)
                    .putLong(modCommandPackage + ".version", modCommandVersion).putLong(modCommandPackage + ".installed", modCommandInstallTime)
                    .remove(modCommandPackage + ".pendingInstalled");
                // A result sent by an older version names no MODs (or only its GM and Lua switches): what is applied is then
                // unknown, or read from those switches, not an earlier record.
                if (modCommandModIds != null) applied.putString(modCommandPackage + ".modIds", modCommandModIds);
                else applied.remove(modCommandPackage + ".modIds");
                if (modCommandMods != null) applied.putString(modCommandPackage + ".mods", modCommandMods);
                else applied.remove(modCommandPackage + ".mods");
                // What the build was made of (ModRefresh): none is "unknown", taken as current until the next server update.
                if (modCommandFingerprint != null) applied.putString(modCommandPackage + ".modFingerprint", modCommandFingerprint);
                else applied.remove(modCommandPackage + ".modFingerprint");
                if (modCommandUpdates >= 0) applied.putInt(modCommandPackage + ".modUpdates", modCommandUpdates);
                else applied.remove(modCommandPackage + ".modUpdates");
                committed = applied.commit();
                String recorded = modCommandModIds != null ? modCommandModIds : modCommandMods == null ? null : "earlier switches " + modCommandMods;
                LauncherLog.event("mod", "applied MODs recorded: " + (recorded == null ? "unknown" : recorded.isEmpty() ? "none" : recorded)
                    + ", content " + (modCommandFingerprint == null ? "unknown" : modCommandFingerprint) + (auto ? " (MOD update)" : "")
                    + (committed ? "" : " (SAVE FAILED)"));
            }
            if (!committed) {
                modLabelRes = R.string.apply_mods;
                modFailed(auto, "MOD_STALE", outcome == ModFlow.Result.RECORD ? "Could not save the applied MOD state"
                    : "The MOD answer does not name its game");
                return;
            }
            if (auto) {
                // The game was closed for it (keep-game), so no restart is asked for: home just says the MODs are new.
                if (errorText != null && lastErrorCode != null && lastErrorCode.startsWith("MOD_")) errorText = null;
                notice = getString(R.string.mods_updated);
                modLabelRes = R.string.apply_mods;
            } else {
                errorText = null;
                modLabelRes = forShownGame ? R.string.applied_restart : R.string.apply_mods;
            }
            record(auto ? "Client MOD update completed" : "Client MOD command completed");
            render();
        } else {
            String detail = !stderr.isEmpty() ? stderr : (!errorMessage.isEmpty() ? errorMessage : "exit " + exitCode);
            // Stopped before it touched the game (Shizuku not reached, the game still running, another job's lock...): what
            // was applied before is still applied, so PLAY need not ask for a new apply or restore because of this.
            if (modCommandPackage != null && intent.hasExtra("modPreviousGate") && ModFlow.failedBeforeChange(detail, restoringResult)
                    && ModSelection.PENDING.equals(getSharedPreferences("gate-mod-state", MODE_PRIVATE).getString(modCommandPackage, null))) {
                restoreModState(modCommandPackage, intent.getStringExtra("modPreviousGate"),
                    "MOD command stopped before it changed the game's files");
            }
            // Shizuku was not reached: the screen shows the Shizuku step (one button) instead of the last "running".
            ModFlow.Shizuku seen = ModFlow.shizukuAfterFailure(detail);
            if (seen != ModFlow.Shizuku.UNCHANGED && !shizukuChecking) {
                shizukuRunning = seen == ModFlow.Shizuku.STOPPED ? Boolean.FALSE : null;
                shizukuUnauthorized = seen == ModFlow.Shizuku.UNAUTHORIZED;
                LauncherLog.event("mod", "MOD command could not reach Shizuku: shown as " + seen + " until the next check");
            }
            modLabelRes = retryLabel;
            // The whole tail, not the last line: that is always the "phase=... failed" trailer, and the reason is above it.
            if (auto) {
                modFailed(true, "MOD_APPLY", detail.length() > 2000 ? detail.substring(detail.length() - 2000) : detail);
                return;
            }
            // Keep this line as it is: the release build's error reporting is inserted right before it.
            reportError("MOD_APPLY", detail.length() > 2000 ? detail.substring(detail.length() - 2000) : detail);
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        LauncherLog.event("life", "onNewIntent " + describeIntent(intent) + " screen=" + screen);
        setIntent(intent);
        if (openMainIfFromAlert(intent, "onNewIntent")) render();
        shortcut = LauncherShortcuts.take(intent);
        shortcutTries = 0;
        runShortcut();
        handleDebugIntent(intent);
    }

    /**
     * A home-screen shortcut (long-press on the app icon): the log export, or the database tool once this phone's server
     * answers. It waits a few seconds for the service check after a cold start; if the server is still not up, the main
     * screen says so, as its database row does.
     */
    private void runShortcut() {
        ui.removeCallbacks(shortcutRun);
        String kind = shortcut;
        if (kind == null || !visible) return;
        if (QuickPlay.needsArming(kind)) {
            runQuickPlay(kind);
            return;
        }
        if (LauncherShortcuts.LOGS.equals(kind)) {
            shortcut = null;
            LauncherLog.event("nav", "home-screen shortcut: log export");
            if (screen != Screen.EXPORT) go(Screen.EXPORT);
            return;
        }
        if (dbToolReady()) {
            shortcut = null;
            LauncherLog.event("nav", "home-screen shortcut: database tool");
            DbToolAccess.open(this, runtimeState.databasePassword, DB_TOOL_REQUEST, () -> {
                errorText = getString(R.string.dbtool_unavailable);
                render();
            });
            return;
        }
        if (++shortcutTries < LauncherShortcuts.WAIT_TRIES) {
            ui.postDelayed(shortcutRun, LauncherShortcuts.WAIT_STEP_MS);
            return;
        }
        shortcut = null;
        LauncherLog.event("nav", "home-screen shortcut: database tool, but the server is not up; main screen");
        backStack.clear();
        screen = Screen.MAIN;
        notice = getString(R.string.dbtool_needs_server);
        render();
    }

    /**
     * PLAY from the app icon's shortcut or the Quick Settings tile ({@link QuickPlay}): the home screen, then exactly what
     * its PLAY button does now, once. It waits a few seconds for the first checks after a cold start and for the launcher
     * to be in front with no question open; setup, a missing game or other work is left to the home screen's one button.
     */
    private void runQuickPlay(String kind) {
        if (LauncherShortcuts.HOME.equals(kind)) {
            shortcut = null;
            LauncherLog.event("nav", "PLAY tile while running: home screen" + busyFlags());
            showHomeForQuickPlay();
            return;
        }
        HomeAction home = homeAction();
        QuickPlay.State state = new QuickPlay.State();
        state.setupScreen = fullScreenWizard;
        state.setupChecking = wizardStep == SetupFlow.Step.CHECKING || wizardStep == SetupFlow.Step.BUSY;
        state.inFront = windowFocused;
        state.home = home.action;
        state.tries = shortcutTries;
        QuickPlay.Run run = QuickPlay.decide(state);
        if (run == QuickPlay.Run.WAIT) {
            shortcutTries++;
            ui.postDelayed(shortcutRun, QuickPlay.WAIT_STEP_MS);
            return;
        }
        shortcut = null;
        LauncherLog.event("play", "Quick PLAY (shortcut or tile): " + run + " after " + shortcutTries + " wait(s); home action "
            + home + ", wizard " + (fullScreenWizard ? "full:" : "") + wizardStep + ", in front " + windowFocused + busyFlags());
        showHomeForQuickPlay();
        if (run == QuickPlay.Run.PLAY) {
            onPrimary();
        } else if (run == QuickPlay.Run.BUSY) {
            notice = getString(R.string.quick_play_busy);
            render();
        }
    }

    private void showHomeForQuickPlay() {
        if (screen == Screen.MAIN && backStack.isEmpty()) return;
        backStack.clear();
        screen = Screen.MAIN;
        render();
        scroll.scrollTo(0, 0);
    }

    private boolean dbToolReady() {
        return !customServer() && runtimeState.mode == RuntimeState.Mode.LOCAL && runtimeState.databasePassword != null
            && servicesReady() && startDeadline == 0 && updatePhase == Phase.IDLE;
    }

    /**
     * Opened from an alert notification ("the game server stopped", "game connection turned off"): the main screen,
     * where that problem and its fix are shown, instead of the sub-screen that happened to be open. True when it moved.
     */
    private boolean openMainIfFromAlert(Intent intent, String when) {
        boolean fromAlert;
        try {
            fromAlert = intent != null && intent.getBooleanExtra(NotificationIds.EXTRA_FROM_ALERT, false);
        } catch (RuntimeException unreadable) {
            return false;
        }
        if (!fromAlert) return false;
        intent.removeExtra(NotificationIds.EXTRA_FROM_ALERT);
        LauncherLog.event("nav", "opened from an alert notification (" + when + "): main screen instead of " + screen
            + " (depth " + backStack.size() + ")");
        backStack.clear();
        screen = Screen.MAIN;
        return true;
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        StringBuilder answers = new StringBuilder();
        for (int index = 0; index < permissions.length; index++) {
            boolean grant = index < grantResults.length && grantResults[index] == PackageManager.PERMISSION_GRANTED;
            if (answers.length() > 0) answers.append(", ");
            answers.append(permissions[index]).append('=').append(grant ? "granted" : "denied");
            if (!grant) answers.append(shouldShowRequestPermissionRationale(permissions[index]) ? " (may ask again)" : " (not asked again)");
        }
        LauncherLog.event("perm", requestName(requestCode) + "(" + requestCode + ") answered: "
            + (answers.length() == 0 ? "cancelled, no answer" : answers) + " screen=" + screen);
        if (requestCode == NOTIFICATION_PERMISSION_REQUEST) {
            // Granted or not, PLAY goes on: the notifications only tell about problems while the game runs.
            // Only PLAY asks this question (askPlayQuestions).
            playQuestion = 0;
            continuePlayAfterQuestion("Notification question answered");
            return;
        }
        if (requestCode == WIZARD_PERMISSION_REQUEST) {
            boolean allowed = checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED;
            // The "Allow" fix worked: its error no longer applies.
            if (allowed && errorFix == ErrorHints.Fix.ALLOW_TERMUX && errorText != null && errorText == errorFixText) errorText = null;
            // The same goes for a game-files notice whose button was "Allow".
            if (allowed && clientCdnNotice != null && clientCdnNotice.fix() == ErrorHints.Fix.ALLOW_TERMUX) clientCdnNotice = null;
            if (allowed && clientAuditNotice != null && clientAuditNotice.fix() == ErrorHints.Fix.ALLOW_TERMUX) clientAuditNotice = null;
            // A "Deny" in the dialog: say once, in a line, why it is needed. A cancelled dialog (no answer) says nothing.
            if (!allowed && grantResults.length > 0) reportError("TERMUX_PERMISSION", ErrorHints.TERMUX_PERMISSION_DENIED);
            checkTermuxStatus();
            if (screen == Screen.MOD) checkShizuku();
            refreshWizard();
            return;
        }
        boolean granted = grantResults.length == 1 && grantResults[0] == PackageManager.PERMISSION_GRANTED;
        if (requestCode == CLIENT_CDN_PERMISSION_REQUEST) {
            String requested = pendingCdnApply;
            String operation = pendingCdnOperation;
            pendingCdnApply = null;
            pendingCdnOperation = null;
            for (RegionProfile region : REGIONS) if (region.name.equals(requested)) {
                if (granted) runClientCdn(region, operation);
                else setClientNotice(region.name, getString(R.string.err_termux_permission), true, operation != null, ErrorHints.Fix.ALLOW_TERMUX);
                break;
            }
            return;
        }
        if (requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) {
            if (granted) runTermuxStack(requestCode == TERMUX_STOP_PERMISSION_REQUEST);
            else {
                reportError("TERMUX_PERMISSION", "Permission not granted");
                if (requestCode == TERMUX_PERMISSION_REQUEST) endPlayIfNotStarted(false, false, "the Termux permission was not granted");
            }
        } else if (requestCode == TERMUX_UPDATE_PERMISSION_REQUEST) {
            if (granted) requestRuntimeUpdate();
            else reportError("TERMUX_PERMISSION", "Permission not granted");
        } else if (requestCode == TERMUX_MOD_PERMISSION_REQUEST) {
            ModSelection selection = pendingModSelection;
            pendingModSelection = null;
            if (granted && selection != null) runTermuxMods(selection);
            // A dialog closed without an answer says nothing; a "Deny" says once why the permission is needed.
            else if (!granted && grantResults.length > 0) reportError("TERMUX_PERMISSION", ErrorHints.TERMUX_PERMISSION_DENIED);
            else render();
        }
    }

    private void prepareVpn() {
        RegionProfile region = selectedRegion();
        if (!installed(clientPackage(region))) {
            Toast.makeText(this, getString(R.string.client_not_found, region.name), Toast.LENGTH_SHORT).show();
            playFlow = LogFlow.end(playFlow, "stopped: the game is not installed");
            playStep = 0;
            refreshWizard();
            return;
        }
        Intent prepare;
        try {
            prepare = VpnService.prepare(this);
        } catch (RuntimeException blocked) {
            vpnBlocked(blocked, "before the relay start");
            return;
        }
        LauncherLog.event("vpn", prepare != null ? "VPN consent needed: asking" : "VPN consent already given: starting relay");
        LogFlow.step(playFlow, prepare != null ? "asking for VPN consent" : "starting the relay VPN");
        if (prepare != null) {
            try {
                startActivityForResult(prepare, VPN_REQUEST);
            } catch (RuntimeException unavailable) {
                // Some phones leave Android's VPN consent screen out, or a work profile blocks it.
                vpnBlocked(unavailable, "opening the consent screen");
            }
        } else {
            startRelayVpn();
        }
    }

    /**
     * Android refused to let any VPN be asked for: VpnService.prepare throws IllegalStateException ("Unavailable in lockdown
     * mode") while another app's always-on VPN blocks every other VPN, and a phone without the consent screen or a work
     * profile's policy refuses too. Without this the PLAY tap crashed the launcher. The play stops with the VPN error,
     * whose button opens the VPN settings where the other VPN is turned off.
     */
    private void vpnBlocked(RuntimeException error, String where) {
        logThrowable("vpn", "VPN consent could not be asked " + where + " (another app's always-on VPN or a policy blocks it)", error);
        playFlow = LogFlow.end(playFlow, "stopped: Android refused the VPN consent " + where);
        playStep = 0;
        reportError("VPN_DENIED", "VPN unavailable: " + ErrorHints.describe(error));
        refreshWizard();
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != OFFICIAL_APK_REQUEST && requestCode != OFFICIAL_UNINSTALL_REQUEST) {
            LauncherLog.event("life", "result " + requestName(requestCode) + "(" + requestCode + "): "
                + (resultCode == RESULT_OK ? "OK" : resultCode == RESULT_CANCELED ? "CANCELED" : String.valueOf(resultCode))
                + " data=" + (data != null) + " playStep=" + playStep);
        }
        if (requestCode == TERMUX_BATTERY_SETUP_REQUEST || requestCode == LAUNCHER_BATTERY_SETUP_REQUEST) {
            if (requestCode != batteryQuestion) return;
            batteryQuestion = 0;
            LauncherLog.event("wizard", "Battery setup returned: Termux limited=" + TermuxBattery.limited(this)
                + ", launcher limited=" + TermuxBattery.launcherLimited(this));
            ui.post(this::resumeBatteryInstall);
        } else if (requestCode == OFFICIAL_APK_REQUEST) {
            if (LauncherDebug.isEnabled(this)) {
                prepareOfficialApks(resultCode == RESULT_OK ? data : null);
            }
        } else if (requestCode == DEV_INSPECT_APK_REQUEST) {
            if (LauncherDebug.isEnabled(this) && resultCode == RESULT_OK && data != null) {
                inspectPickedApk(data.getData());
            }
        } else if (requestCode == OFFICIAL_UNINSTALL_REQUEST) {
            completeOfficialUninstall(resultCode);
        } else if (requestCode == DB_TOOL_REQUEST) {
            // After an import the server must restart before it uses the new data; the player chose to do that now.
            if (resultCode == RESULT_OK && data != null && data.getBooleanExtra(DbToolActivity.EXTRA_RESTART, false)) {
                restartServer(false);
                if (startDeadline == 0) {
                    notice = getString(R.string.dbtool_restart_manual);
                    render();
                }
            }
        } else if (requestCode == PLAY_VPN_REQUEST) {
            playQuestion = 0;
            if (resultCode == RESULT_OK) {
                playVpnAnswered = true;
                continuePlayAfterQuestion("VPN consent given at the PLAY tap");
            } else {
                LauncherLog.event("play", "VPN consent refused at the PLAY tap: nothing was started");
                reportError("VPN_DENIED", "VPN consent not granted");
                refreshWizard();
            }
        } else if (requestCode == VPN_REQUEST && resultCode == RESULT_OK) {
            if (playStep == 2) startRelayVpn();
        } else if (requestCode == VPN_REQUEST) {
            playFlow = LogFlow.end(playFlow, "stopped: VPN consent not granted");
            playStep = 0;
            reportError("VPN_DENIED", "VPN consent not granted");
            refreshWizard();
        } else if (requestCode == LOG_FOLDER_REQUEST) {
            exportPickerOpen = false;
            Uri picked = resultCode == RESULT_OK && data != null ? data.getData() : null;
            if (picked != null && !logFolderAccepted(picked)) {
                LauncherLog.event("export", "Picked log folder rejected: not Download or Download/InfiniteLoop"
                    + (logFolderAskedAgain ? "; exporting without the server logs" : "; asking again"));
                LogFlow.step(exportFlow, "log folder rejected" + (logFolderAskedAgain ? " twice" : ""));
                if (!logFolderAskedAgain) {
                    logFolderAskedAgain = true;
                    chooseLogFolder(R.string.log_folder_wrong);
                    return;
                }
                // A second wrong folder: the zip still comes, with the app's own logs, as after a cancel.
                picked = null;
            }
            logFolder = picked;
            if (logFolder != null) {
                try {
                    getContentResolver().takePersistableUriPermission(logFolder, Intent.FLAG_GRANT_READ_URI_PERMISSION);
                    getPreferences(MODE_PRIVATE).edit().putString("serverLogFolder", logFolder.toString()).apply();
                } catch (SecurityException ignored) {
                    logThrowable("export", "Log folder permission could not be kept", ignored);
                }
            }
            LogFlow.step(exportFlow, "log folder " + (logFolder == null ? "not chosen" : "chosen"));
            if (restoringExportCapture) exportAfterRestore = true;
            else buildZip();
        }
    }

    private Uri savedLogFolder() {
        String saved = getPreferences(MODE_PRIVATE).getString("serverLogFolder", null);
        if (saved == null) return null;
        Uri folder = Uri.parse(saved);
        if (logFolderAccepted(folder)) return folder;
        // Kept before folders were checked: forgotten, so the next export asks for the right one.
        forgetLogFolder(folder, "the saved log folder is not Download or Download/InfiniteLoop");
        return null;
    }

    private static boolean logFolderAccepted(Uri tree) {
        try {
            return LogFolder.accepted(tree.getAuthority(), DocumentsContract.getTreeDocumentId(tree));
        } catch (IllegalArgumentException notATree) {
            return false;
        }
    }

    /** A saved folder whose read grant was taken back (in Android's settings, or by a reinstall) is asked for again. */
    private void forgetRevokedLogFolder() {
        Uri folder = savedLogFolder();
        if (folder == null) return;
        for (android.content.UriPermission permission : getContentResolver().getPersistedUriPermissions()) {
            if (permission.getUri().equals(folder) && permission.isReadPermission()) return;
        }
        forgetLogFolder(folder, "the read access to the log folder was withdrawn");
    }

    private void forgetLogFolder(Uri folder, String why) {
        getPreferences(MODE_PRIVATE).edit().remove("serverLogFolder").apply();
        logFolderReadable = false;
        try {
            getContentResolver().releasePersistableUriPermission(folder, Intent.FLAG_GRANT_READ_URI_PERMISSION);
        } catch (SecurityException notHeld) {
            // Nothing held: nothing to give back.
        }
        LauncherLog.event("export", "Log folder forgotten: " + why + "; the next export asks for it again");
    }

    /** What the diagnostics text needs from the screen's state, taken on the UI thread; the text itself is built off it. */
    private record DiagnosticsInput(String gamePackage, boolean logFolderSelected, int onlineServices, boolean[] serviceUp,
                                    boolean customServer) { }

    private DiagnosticsInput diagnosticsInput() {
        return new DiagnosticsInput(clientPackage(selectedRegion()), savedLogFolder() != null, onlineServices, serviceUp.clone(),
            customServer());
    }

    /** Package queries and the system snapshot: slow, so never on the UI thread. */
    private String diagnosticsText(DiagnosticsInput input) {
        String gamePackage = input.gamePackage();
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
        text.append("\nLog folder: ").append(input.logFolderSelected() ? "selected" : "not selected");
        int online = input.onlineServices();
        boolean[] up = input.serviceUp();
        text.append("\nServices online: ").append(online < 0 ? "unknown" : online + "/" + SERVICE_PORTS.length);
        if (online >= 0) {
            text.append(" (");
            for (int index = 0; index < SERVICE_PORTS.length; index++) {
                if (index > 0) text.append(", ");
                text.append(SERVICE_PORTS[index]).append(up[index] ? " up" : " down");
            }
            text.append(input.customServer() ? "; custom server" : "").append(")");
        }
        text.append('\n').append(SystemSnapshot.text(this));
        return text.toString();
    }

    private String localizedStep(String step) {
        String amount = ProgressSteps.downloadAmount(step);
        if (amount != null) return getString(R.string.progress_download, amount);
        int id = ProgressSteps.stringFor(step);
        return id == 0 ? step : getString(id);
    }

    private void record(String event) {
        LauncherLog.event("app", event);
    }

    // What the launcher did and why, for the exported log: screens, taps, state changes, Termux commands and their answers.
    // Never the value of a secret: command arguments and outputs that can carry one are reduced to their size.

    /** A Termux command sent and not yet answered, by the action its answer comes back as. */
    private record Dispatch(int id, String what, long sentAt) { }
    private static final Map<String, Dispatch> DISPATCHES = new java.util.concurrent.ConcurrentHashMap<>();
    private static final java.util.concurrent.atomic.AtomicInteger DISPATCH_IDS = new java.util.concurrent.atomic.AtomicInteger();
    /**
     * Answers polled every few seconds (RUNTIME_STATE_ACTION, UPDATE_STATUS_ACTION, CLIENT_CDN_PROGRESS_RESULT): logged when
     * their outcome changes, otherwise counted in the heartbeat and in an "unchanged" line at most every five minutes.
     */
    private static final java.util.Set<String> POLLED_RESULTS = LogDetail.POLLED_ACTIONS;
    /** Answers whose output can hold the database credential or account names: only their sizes are logged. */
    private static final java.util.Set<String> PRIVATE_OUTPUT = java.util.Set.of(RUNTIME_STATE_ACTION, ACCOUNT_CREATE_ACTION);
    private static final java.util.regex.Pattern PLAIN_ARGUMENT = java.util.regex.Pattern.compile("[A-Za-z0-9._,:=+/-]{1,96}");
    private static final long HEARTBEAT_MS = 5 * 60_000;
    private static final int TAIL_LINES = 20;
    private static final int TAIL_CHARS = 2048;
    private int polledSent;
    private int polledAnswered;
    private long heartbeatAt;
    private String probeSeen;
    private long probeMillis = -1;
    private final Map<String, String[]> stateSeen = new java.util.HashMap<>();
    private final Map<String, Long> timersArmed = new java.util.HashMap<>();
    private long startRequestedAt;
    private float tapDownX;
    private float tapDownY;
    private long tapDownAt;
    private long tapAcceptedAt = Long.MIN_VALUE;
    private String cdnPhaseSeen;
    private volatile String accountFailureSeen;

    private static String clip(String text, int max) {
        if (text == null) return "null";
        String flat = text.replace('\n', ' ').replace('\r', ' ');
        return flat.length() <= max ? flat : flat.substring(0, max) + "…(" + flat.length() + " chars)";
    }

    /** The end of a command's output: at most TAIL_LINES lines and TAIL_CHARS characters. */
    private static String tail(String text) {
        if (text == null || text.trim().isEmpty()) return "";
        String kept = lastLines(text.trim(), TAIL_LINES);
        return kept.length() > TAIL_CHARS ? "…" + kept.substring(kept.length() - TAIL_CHARS) : kept;
    }

    private static String shortAction(String action) {
        if (action == null) return "no result";
        return action.startsWith("jp.cradle.link.") ? action.substring("jp.cradle.link.".length()) : action;
    }

    private static String seconds(long millis) {
        return String.format(Locale.ROOT, "%.1fs", millis / 1000.0);
    }

    private static String deadline(long at, long now) {
        return at == 0 ? "off" : "in " + seconds(at - now);
    }

    /** Class, message, cause chain and the first frames of each: enough to place a swallowed failure. */
    private static void logThrowable(String tag, String what, Throwable error) {
        StringBuilder text = new StringBuilder(what);
        int depth = 0;
        for (Throwable cause = error; cause != null && depth < 4; cause = cause.getCause(), depth++) {
            text.append(depth == 0 ? ": " : "\ncaused by: ").append(cause.getClass().getName());
            if (cause.getMessage() != null) text.append(": ").append(clip(cause.getMessage(), 300));
            StackTraceElement[] frames = cause.getStackTrace();
            for (int index = 0; index < Math.min(8, frames.length); index++) text.append("\n  at ").append(frames[index]);
            if (frames.length > 8) text.append("\n  … ").append(frames.length - 8).append(" more");
            if (cause.getCause() == cause) break;
        }
        LauncherLog.event(tag, text.toString());
    }

    /**
     * A Termux command in words: the setup.sh subcommand and its arguments, a script only by size. Arguments that may be
     * secret (account names, anything that is not a plain word, a validated address or a hash) are reduced to their size.
     */
    static String describeCommand(String[] args) {
        if (args == null || args.length == 0) return "(no arguments)";
        StringBuilder text = new StringBuilder();
        int next = 0;
        if (args.length >= 2 && "-c".equals(args[0])) {
            String name = args.length >= 3 ? args[2] : null;
            if ("infinite-loop".equals(name)) text.append("setup.sh");
            else {
                text.append("bash -c <script ").append(args[1] == null ? 0 : args[1].length()).append(" chars #")
                    .append(Integer.toHexString(String.valueOf(args[1]).hashCode())).append('>');
                if (name != null) text.append(' ').append(argument(name));
            }
            next = Math.min(args.length, 3);
        } else if (args[0] != null && args[0].endsWith("/setup.sh")) {
            text.append("setup.sh");
            next = 1;
        }
        String command = next < args.length && args[next] != null ? args[next] : "";
        boolean privateArguments = command.startsWith("account");
        for (int index = next; index < args.length; index++) {
            if (text.length() > 0) text.append(' ');
            String value = args[index] == null ? "" : args[index];
            if (value.startsWith("--config-key=")) text.append("--config-key=<redacted>");
            else text.append(index > next && privateArguments ? "<" + value.length() + " chars>" : argument(value));
        }
        return text.toString();
    }

    private static String argument(String value) {
        if (value == null) return "null";
        if (value.isEmpty()) return "''";
        if (value.contains("://")) {
            // Only what kind of address it is (scheme, loopback/private/public/host name, port), never the address itself.
            return LogDetail.address(value);
        }
        if (value.matches("[0-9a-fA-F]{32,}")) return value.substring(0, 12) + "…";
        return PLAIN_ARGUMENT.matcher(value).matches() ? value : "<" + value.length() + " chars>";
    }

    /** The error code for a Termux command that could not be sent, so the message offers the fix that applies. */
    private String termuxSendFailureCode() {
        return ErrorHints.termuxSendFailure(installed(TERMUX_PACKAGE), packageDisabled(TERMUX_PACKAGE),
            checkSelfPermission(TERMUX_RUN_PERMISSION) == PackageManager.PERMISSION_GRANTED);
    }

    /** Why a Termux command could not be sent, from what this side can see. */
    private String termuxRefusal() {
        if (!installed(TERMUX_PACKAGE)) return "Termux not installed";
        if (packageDisabled(TERMUX_PACKAGE)) return "Termux disabled";
        if (checkSelfPermission(TERMUX_RUN_PERMISSION) != PackageManager.PERMISSION_GRANTED) return "run permission not granted";
        return "Termux refused the command: service missing, start blocked or SecurityException";
    }

    /** Notes a Termux command that was sent, or could not be; result is the action its answer comes back as. */
    private void logDispatch(String result, String[] args, boolean sent, String failure) {
        long now = SystemClock.elapsedRealtime();
        int id = DISPATCH_IDS.incrementAndGet();
        boolean polled = result != null && POLLED_RESULTS.contains(result);
        String what = describeCommand(args);
        if (sent && result != null) {
            Dispatch earlier = DISPATCHES.put(result, new Dispatch(id, what, now));
            if (earlier != null && !polled) {
                LauncherLog.event("termux", "#" + earlier.id() + " " + shortAction(result) + " replaced by #" + id
                    + " before it answered (" + (now - earlier.sentAt()) + " ms); its answer will be dropped");
            }
        }
        if (polled && sent) {
            polledSent++;
            return;
        }
        String line = "#" + id + (sent ? " sent " : " NOT SENT ") + what + " -> " + shortAction(result)
            + (sent ? "" : " (" + failure + ")") + " [screen=" + screen + " phase=" + updatePhase + " play=" + playStep + "]";
        if (polled) LogDetail.polled("termux", "dispatch " + shortAction(result), "not sent: " + failure, line);
        else LauncherLog.event("termux", line);
    }

    private String polledSummary(String action, String stdout) {
        if (RUNTIME_STATE_ACTION.equals(action)) {
            RuntimeState state = RuntimeState.read(stdout);
            return "mode=" + state.mode + (state.address == null ? "" : " address=" + LogDetail.address(state.address))
                + (state.databasePassword == null ? "" : " mongo=locked");
        }
        String last = lastLines(stdout.trim(), 1);
        return last.isEmpty() ? "(empty)" : clip(last, 160);
    }

    /** Notes a Termux answer: what came back, how long it took, and the end of its output when that holds no secret. */
    private void logTermuxResult(Intent intent) {
        String action = intent.getAction();
        if (action == null) return;
        Bundle result = intent.getBundleExtra("result");
        Dispatch sent = DISPATCHES.remove(action);
        long took = sent == null ? -1 : SystemClock.elapsedRealtime() - sent.sentAt();
        String head = (sent == null ? "#?" : "#" + sent.id()) + " " + shortAction(action) + " answered"
            + (took < 0 ? " (no command known in this process: sent before a restart or a repeat)" : " in " + took + " ms");
        if (result == null) {
            LauncherLog.event("termux", head + ": no result bundle");
            return;
        }
        int exit = result.getInt("exitCode", -1);
        int err = result.getInt("err", Activity.RESULT_OK);
        String errmsg = result.getString("errmsg", "");
        String stdout = result.getString("stdout", "");
        String stderr = result.getString("stderr", "");
        String codes = "exit=" + exit + " err=" + (err == Activity.RESULT_OK ? "OK" : String.valueOf(err));
        if (POLLED_RESULTS.contains(action)) {
            polledAnswered++;
            String summary = polledSummary(action, stdout == null ? "" : stdout);
            String outcome = codes + " " + summary;
            boolean slow = took > 15_000;
            String shown = errmsg == null || errmsg.isEmpty() ? "" : " errmsg=" + clip(errmsg, 300);
            LogDetail.polled("termux", "answer " + shortAction(action),
                (outcome + (slow ? " slow" : "") + shown).replaceAll("[0-9]+", "#"),
                head + ": " + outcome + (slow ? " (slow)" : "") + shown);
            return;
        }
        StringBuilder text = new StringBuilder(head).append(": ").append(codes)
            .append(" stdout=").append(stdout == null ? 0 : stdout.length())
            .append(" chars stderr=").append(stderr == null ? 0 : stderr.length()).append(" chars");
        if (errmsg != null && !errmsg.isEmpty()) text.append(" errmsg=").append(clip(errmsg, 300));
        if (sent != null) text.append(" for ").append(sent.what());
        if (PRIVATE_OUTPUT.contains(action)) {
            text.append(" (output not logged: it can hold credentials or account names)");
        } else {
            String out = tail(stdout);
            String errors = tail(stderr);
            if (!out.isEmpty()) text.append("\nstdout tail:\n").append(out);
            if (!errors.isEmpty()) text.append("\nstderr tail:\n").append(errors);
        }
        LauncherLog.event("termux", text.toString());
    }

    private void ignoredResult(String action, String why) {
        LauncherLog.event("termux", shortAction(action) + " answer ignored: " + why);
    }

    private void armTimer(String name) {
        timersArmed.put(name, SystemClock.elapsedRealtime());
    }

    private String timerAge(String name) {
        Long armed = timersArmed.remove(name);
        return armed == null ? "an unknown time (armed by an earlier screen)" : (SystemClock.elapsedRealtime() - armed) + " ms";
    }

    /** One line, at most every five minutes while the screen shows: where things stand, for logs with long quiet stretches. */
    private void heartbeat() {
        long now = SystemClock.elapsedRealtime();
        if (heartbeatAt != 0 && now - heartbeatAt < HEARTBEAT_MS) return;
        heartbeatAt = now;
        Runtime heap = Runtime.getRuntime();
        StringBuilder pending = new StringBuilder();
        for (Map.Entry<String, Dispatch> entry : DISPATCHES.entrySet()) {
            if (pending.length() > 0) pending.append(',');
            pending.append(shortAction(entry.getKey())).append('#').append(entry.getValue().id())
                .append('@').append((now - entry.getValue().sentAt()) / 1000).append('s');
        }
        LauncherLog.event("heartbeat", "screen=" + screen + " depth=" + backStack.size()
            + " wizard=" + (fullScreenWizard ? "full:" : "") + wizardStep + "/" + wizardBase
            + " phase=" + updatePhase + " play=" + playStep + " start=" + deadline(startDeadline, now)
            + " services=" + (probeSeen == null ? "unknown" : probeSeen) + " probe=" + probeMillis + "ms"
            + " runtime=" + runtimeState.mode + " vpn=" + vpnConnected
            + " termuxReady=" + termuxStatusReady + (termuxStatusAssumed ? "(assumed)" : "")
            + " runtimeInstalled=" + runtimeStatusInstalled
            + " running=" + (runningSince == 0 ? "no" : seconds(now - runningSince))
            + " polled sent/answered=" + polledSent + "/" + polledAnswered
            + " waiting=[" + pending + "]"
            + " heap=" + ((heap.totalMemory() - heap.freeMemory()) >> 20) + "/" + (heap.maxMemory() >> 20) + "MB");
        polledSent = 0;
        polledAnswered = 0;
    }

    private void track(StringBuilder changes, String name, Object key, String shown) {
        String value = String.valueOf(key);
        String display = shown == null ? value : shown;
        String[] before = stateSeen.put(name, new String[] {value, display});
        if (before != null && before[0].equals(value)) return;
        if (changes.length() > 0) changes.append(", ");
        changes.append(name).append(before == null ? "=" + display : " " + before[1] + " -> " + display);
    }

    /** Logs the fields that decide what the launcher does next, when any of them changed since the last look. */
    private void trackState() {
        long now = SystemClock.elapsedRealtime();
        PlayTileService.publish(this, !customServer() && servicesReady(), playStep != 0 || startDeadline != 0, vpnConnected);
        StringBuilder changes = new StringBuilder();
        track(changes, "phase", updatePhase, null);
        track(changes, "playStep", playStep, null);
        track(changes, "startDeadline", startDeadline, deadline(startDeadline, now));
        track(changes, "stopping", stopping, null);
        track(changes, "stoppingRemote", stoppingRemote, null);
        track(changes, "restartAfterStop", restartStackAfterStop, null);
        track(changes, "playAfterRestart", playAfterRestart, null);
        track(changes, "playAfterMods", playAfterMods, null);
        track(changes, "lastTimedOut", lastTimedOut, null);
        track(changes, "maintenance", maintenanceRequested, null);
        track(changes, "maintenanceDeadline", maintenanceDeadline, deadline(maintenanceDeadline, now));
        track(changes, "accountChanging", accountChanging, null);
        track(changes, "accountDeleting", accountDeleting, null);
        track(changes, "playerSyncing", playerSyncing, null);
        track(changes, "playerSynced", playerSynced, null);
        track(changes, "players", playerNames.size(), null);
        track(changes, "runtime", runtimeState.mode + (runtimeState.address == null ? "" : " " + runtimeState.address)
            + (runtimeState.databasePassword == null ? "" : " mongo=locked"),
            runtimeState.mode + (runtimeState.address == null ? "" : " " + LogDetail.address(runtimeState.address))
            + (runtimeState.databasePassword == null ? "" : " mongo=locked"));
        track(changes, "termuxReady", termuxStatusReady, null);
        track(changes, "termuxAssumed", termuxStatusAssumed, null);
        track(changes, "runtimeInstalled", runtimeStatusInstalled, null);
        track(changes, "installAfterStatus", installAfterStatus, null);
        track(changes, "installWhenTermuxAnswers", installWhenTermuxAnswers, null);
        track(changes, "setupFailed", setupFailed, null);
        track(changes, "setupFinished", setupFinished, null);
        track(changes, "noClientDismissed", noClientDismissed, null);
        track(changes, "clientInstalled", clientInstalled, null);
        track(changes, "region", selectedRegion().name, null);
        track(changes, "vpnConnected", vpnConnected, null);
        track(changes, "vpnStartDeadline", vpnStartDeadline, deadline(vpnStartDeadline, now));
        track(changes, "relayRetried", relayRetried, null);
        track(changes, "relayStartPending", relayStartPending, null);
        track(changes, "playWaitingForProbe", playWaitingForProbe, null);
        track(changes, "preloadPlayRegion", preloadPlayRegion, null);
        track(changes, "preloadWaitingForProbe", preloadWaitingForProbe, null);
        track(changes, "appUpdating", appUpdating, null);
        track(changes, "availableTag", availableTag, null);
        track(changes, "updateChecking", updateChecking, null);
        track(changes, "updateCheckFailed", updateCheckFailed, null);
        track(changes, "runtimeMetadataChecking", runtimeMetadataChecking, null);
        track(changes, "dependencyBusy", dependencyBusy, null);
        track(changes, "dependencyFailures", dependencyFailures, null);
        track(changes, "modBusy", modBusy, null);
        track(changes, "modRestoring", modRestoring, null);
        track(changes, "modAuto", modAuto, null);
        track(changes, "uninstallBusy", unBusy, null);
        track(changes, "uninstallDone", (screen == Screen.UNINSTALL && shownRestore == UninstallState.Restore.DONE ? "mod " : "") + (serverDataGone() ? "data " : "") + (unFilesDone ? "files" : ""), null);
        track(changes, "clientCdnApplying", clientCdnApplying == null ? null : clientCdnApplying + "/" + clientCdnOperation, null);
        track(changes, "clientCdnWorking", clientCdnWorking, null);
        track(changes, "distributionLoading", distributionLoading, null);
        track(changes, "shizuku", (shizukuChecking ? "checking " : "") + shizukuRunning + (shizukuUnauthorized ? " unauthorized" : ""), null);
        track(changes, "collectingClientLog", collectingClientLog, null);
        track(changes, "export", exportPhase + "/" + exportStep, null);
        track(changes, "notice", notice, notice == null ? "none" : "'" + clip(notice, 160) + "'");
        track(changes, "error", errorText, errorText == null ? "none" : "'" + clip(errorText, 160) + "'");
        track(changes, "errorFix", errorText != null && errorText == errorFixText ? errorFix : ErrorHints.Fix.NONE, null);
        if (changes.length() > 0) LauncherLog.event("state", changes + " [screen=" + screen + "]");
        endSettledFlows();
    }

    /** Ends the flows whose work is no longer under way though no line ended them: a path that only reset its flag. */
    private void endSettledFlows() {
        String error = lastErrorCode == null ? "" : " (last error shown: " + lastErrorCode + ")";
        if (playStep == 0 && playBegun && playFlow != null) {
            playBegun = false;
            playFlow = LogFlow.end(playFlow, "ended without a launch: play step back to 0" + error);
        }
        if (startDeadline == 0 && serverFlow != null) {
            serverFlow = LogFlow.end(serverFlow, "no longer awaited: the start/stop deadline was cleared" + error);
        }
        if (updatePhase == Phase.IDLE && !runtimeMetadataChecking && runtimeFlow != null) {
            runtimeFlow = LogFlow.end(runtimeFlow, "ended: the update phase is idle again" + error);
        }
        if (!maintenanceRequested && !accountDeleting && maintenanceFlow != null) {
            maintenanceFlow = LogFlow.end(maintenanceFlow, "ended: no maintenance under way" + error);
        }
    }

    /** The parts of the state that explain an error, in one bracket. */
    private String errorContext() {
        return " [screen=" + screen + (fullScreenWizard ? "/wizard" : "") + " step=" + wizardStep + "/" + wizardBase
            + " phase=" + updatePhase + " play=" + playStep + " start=" + deadline(startDeadline, SystemClock.elapsedRealtime())
            + (stopping ? " stopping" : "") + " runtime=" + runtimeState.mode
            + " services=" + (onlineServices < 0 ? "unknown" : onlineServices + "/" + SERVICE_PORTS.length)
            + " termuxReady=" + termuxStatusReady + (termuxStatusAssumed ? "(assumed)" : "")
            + " runtimeInstalled=" + runtimeStatusInstalled + "]";
    }

    /** What is busy right now, for a tap that may be refused because of it; empty when nothing is. */
    private String busyFlags() {
        List<String> busy = new ArrayList<>();
        if (startDeadline != 0) busy.add(stopping ? "stopping" : "starting");
        if (updatePhase != Phase.IDLE) busy.add("update " + updatePhase);
        if (playStep != 0) busy.add("play " + playStep);
        if (modBusy) busy.add("mod");
        if (dependencyBusy) busy.add("dependency");
        if (appUpdating) busy.add("app update");
        if (accountChanging) busy.add("account");
        if (maintenanceRequested) busy.add("maintenance");
        if (unBusy != 0) busy.add("uninstall " + unBusy);
        if (clientCdnApplying != null) busy.add("client files");
        if (exportPhase == 1) busy.add("export");
        return busy.isEmpty() ? "" : " [busy: " + String.join(", ", busy) + "]";
    }

    private static String describeIntent(Intent intent) {
        if (intent == null) return "intent=none";
        StringBuilder text = new StringBuilder("action=").append(intent.getAction())
            .append(" flags=0x").append(Integer.toHexString(intent.getFlags()));
        if (intent.getCategories() != null) text.append(" categories=").append(intent.getCategories());
        if (intent.getData() != null) text.append(" data=").append(intent.getData().getScheme()).append(":…");
        try {
            Bundle extras = intent.getExtras();
            if (extras != null) text.append(" extras=").append(new java.util.TreeSet<>(extras.keySet()));
        } catch (RuntimeException unreadable) {
            text.append(" extras=unreadable (").append(unreadable.getClass().getSimpleName()).append(')');
        }
        return text.toString();
    }

    private static String requestName(int code) {
        switch (code) {
            case VPN_REQUEST: return "VPN";
            case TERMUX_PERMISSION_REQUEST: return "TERMUX_PERMISSION";
            case TERMUX_STOP_PERMISSION_REQUEST: return "TERMUX_STOP_PERMISSION";
            case LOG_FOLDER_REQUEST: return "LOG_FOLDER";
            case TERMUX_MOD_PERMISSION_REQUEST: return "TERMUX_MOD_PERMISSION";
            case TERMUX_UPDATE_PERMISSION_REQUEST: return "TERMUX_UPDATE_PERMISSION";
            case WIZARD_PERMISSION_REQUEST: return "WIZARD_PERMISSION";
            case CLIENT_CDN_PERMISSION_REQUEST: return "CLIENT_CDN_PERMISSION";
            case NOTIFICATION_PERMISSION_REQUEST: return "NOTIFICATION_PERMISSION";
            case PLAY_VPN_REQUEST: return "PLAY_VPN";
            case DB_TOOL_REQUEST: return "DB_TOOL";
            case TERMUX_BATTERY_SETUP_REQUEST: return "TERMUX_BATTERY_SETUP";
            case LAUNCHER_BATTERY_SETUP_REQUEST: return "LAUNCHER_BATTERY_SETUP";
            default: return "request";
        }
    }

    private static String trimLevel(int level) {
        switch (level) {
            case 80: return "COMPLETE";
            case 60: return "MODERATE";
            case 40: return "BACKGROUND";
            case 20: return "UI_HIDDEN";
            case 15: return "RUNNING_CRITICAL";
            case 10: return "RUNNING_LOW";
            case 5: return "RUNNING_MODERATE";
            default: return "level";
        }
    }

    private static String heapNow() {
        Runtime heap = Runtime.getRuntime();
        return " heap=" + ((heap.totalMemory() - heap.freeMemory()) >> 20) + "/" + (heap.maxMemory() >> 20) + "MB";
    }

    /** Controls of the game APK flow are left out of the tap log. */
    private boolean apkFlowText(CharSequence text) {
        if (text == null) return false;
        String value = text.toString();
        return value.equals(getString(R.string.local_apk_patch)) || value.equals(getString(R.string.local_apk_preparing))
            || value.equals(getString(R.string.official_apk_restore)) || value.equals(getString(R.string.official_apk_verify_title))
            || value.equals(getString(R.string.official_apk_failed_title));
    }

    private static View tapTarget(View view, int x, int y) {
        if (view == null || view.getVisibility() != View.VISIBLE) return null;
        int[] at = new int[2];
        view.getLocationOnScreen(at);
        if (x < at[0] || y < at[1] || x >= at[0] + view.getWidth() || y >= at[1] + view.getHeight()) return null;
        if (view instanceof android.view.ViewGroup) {
            android.view.ViewGroup group = (android.view.ViewGroup) view;
            for (int index = group.getChildCount() - 1; index >= 0; index--) {
                View found = tapTarget(group.getChildAt(index), x, y);
                if (found != null) return found;
            }
        }
        return view.isClickable() || view.isLongClickable() ? view : null;
    }

    private static CharSequence firstText(View view) {
        if (view instanceof EditText) return null;
        if (view instanceof TextView) {
            CharSequence text = ((TextView) view).getText();
            return text == null || text.length() == 0 ? null : text;
        }
        if (view instanceof android.view.ViewGroup) {
            android.view.ViewGroup group = (android.view.ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                CharSequence text = firstText(group.getChildAt(index));
                if (text != null) return text;
            }
        }
        return null;
    }

    /** What a tapped control says; never what is typed in a field or which account a row names. Null: not logged. */
    private String tapLabel(View target) {
        if (target instanceof EditText) {
            CharSequence hint = ((EditText) target).getHint();
            return "text field" + (hint == null ? "" : " '" + clip(hint.toString(), 40) + "'");
        }
        CharSequence text = target instanceof TextView ? ((TextView) target).getText() : null;
        if (text == null || text.length() == 0) text = target.getContentDescription();
        if (text == null || text.length() == 0) text = firstText(target);
        if (text == null || text.length() == 0) return target.getClass().getSimpleName() + " (no label)";
        if (apkFlowText(text)) return null;
        String label = text.toString();
        int player = playerLabels.indexOf(label);
        if (player >= 0) {
            boolean current = player < playerNames.size() && playerNames.get(player).equals(playerCurrent);
            return "player account #" + (player + 1) + (current ? " (in use)" : "");
        }
        return "'" + clip(label, 60) + "' (" + target.getClass().getSimpleName() + ")";
    }

    /**
     * Every tap on this window, with the control it landed on: one place instead of a line in each of the many click
     * handlers. Dialogs are other windows; showDialog notes their buttons.
     */
    private void noteTouch(android.view.MotionEvent event) {
        int action = event.getActionMasked();
        if (action == android.view.MotionEvent.ACTION_DOWN) {
            tapDownX = event.getRawX();
            tapDownY = event.getRawY();
            tapDownAt = event.getEventTime();
            return;
        }
        if (action != android.view.MotionEvent.ACTION_UP) return;
        float slop = android.view.ViewConfiguration.get(this).getScaledTouchSlop();
        float dx = event.getRawX() - tapDownX;
        float dy = event.getRawY() - tapDownY;
        if (dx * dx + dy * dy > slop * slop) return;
        View target = tapTarget(getWindow().getDecorView(), Math.round(event.getRawX()), Math.round(event.getRawY()));
        if (target == null) return;
        String label = tapLabel(target);
        if (label == null) return;
        long now = event.getEventTime();
        long held = now - tapDownAt;
        String note = "";
        if (!target.isEnabled()) note = " (disabled: does nothing)";
        else if (target.isClickable() && !(target instanceof EditText)) {
            // The same rule as Widgets.TAPS, so the log says when a second tap was dropped as a double tap.
            if (tapAcceptedAt != Long.MIN_VALUE && now >= tapAcceptedAt && now - tapAcceptedAt < TapGuard.WINDOW_MS) {
                note = " (repeat after " + (now - tapAcceptedAt) + " ms: dropped as a double tap)";
            } else {
                tapAcceptedAt = now;
            }
        }
        if (held >= android.view.ViewConfiguration.getLongPressTimeout()) note += " (long press " + held + " ms)";
        LauncherLog.event("tap", screen + (screen == Screen.MAIN && fullScreenWizard ? "/wizard:" + wizardStep : "") + " "
            + label + note + busyFlags());
    }

    @Override
    public boolean dispatchTouchEvent(android.view.MotionEvent event) {
        try {
            noteTouch(event);
        } catch (RuntimeException error) {
            logThrowable("ui", "Tap could not be noted", error);
        }
        return super.dispatchTouchEvent(event);
    }

    @Override
    protected void onResume() {
        super.onResume();
        LauncherLog.event("life", "onResume screen=" + screen + heapNow());
        // The launcher is open again: "updated, tap to open" has done its job.
        AppReplacedReceiver.clear(this);
        // Answers arrive before onResume: a question still marked open here lost its answer (the system screen was
        // closed some other way), and must not leave PLAY ignoring taps for good. The next tap asks again if needed.
        if (playQuestion != 0) {
            LauncherLog.event("play", "No answer came for " + requestName(playQuestion) + "; PLAY can be tapped again");
            playQuestion = 0;
        }
        resumePendingRelayStart();
        // A vendor may close the settings screen without delivering a result. Recorded attempts prevent a loop.
        if (batteryInstallPending && batteryQuestion != 0) {
            LauncherLog.event("wizard", "Battery question returned without a result; checking actual battery settings");
            batteryQuestion = 0;
        }
        ui.post(this::resumeBatteryInstall);
    }

    /** A relay start Android refused while the launcher was in the background runs once, now that it is in front. */
    private void resumePendingRelayStart() {
        if (!relayStartPending) return;
        boolean connected = GameProxyVpnService.isConnectedFor(clientPackage(selectedRegion()));
        if (RelayStart.retryOnReturn(true, playStep, connected, destroyed)) {
            LauncherLog.event("vpn", "Back in front: starting the relay that was refused in the background");
            startRelayVpn();
        } else {
            relayStartPending = false;
            LauncherLog.event("vpn", "Back in front: the relay start refused in the background is no longer needed (play="
                + playStep + ", connected=" + connected + ")");
        }
    }

    @Override
    protected void onPause() {
        LauncherLog.event("life", "onPause screen=" + screen + " finishing=" + isFinishing());
        trackState();
        super.onPause();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        windowFocused = hasFocus;
        LauncherLog.event("life", "window focus " + (hasFocus ? "gained" : "lost") + " screen=" + screen);
        // A PLAY from the shortcut or the tile waits for the launcher to be in front: go on now rather than at the next try.
        if (hasFocus && QuickPlay.needsArming(shortcut)) runShortcut();
        // Back in front after the system installer (or from elsewhere) with Termux now installed: the next question follows.
        if (hasFocus) {
            askTermuxPermissionIfJustInstalled("launcher in front");
            resumeBatteryInstall();
        }
    }

    @Override
    public void onTrimMemory(int level) {
        super.onTrimMemory(level);
        LauncherLog.event("life", "onTrimMemory " + trimLevel(level) + " (" + level + ")" + heapNow());
    }

    @Override
    public void onLowMemory() {
        super.onLowMemory();
        LauncherLog.event("life", "onLowMemory" + heapNow());
    }

    @Override
    protected void onUserLeaveHint() {
        super.onUserLeaveHint();
        LauncherLog.event("life", "user left the launcher (home or recents) from " + screen + busyFlags());
    }

    /** The launcher's log from disk, earlier runs included; read off the UI thread. */
    private static String launcherLogText() {
        return LogRedaction.LAUNCHER_LOG_MARKER + LauncherLog.read(LAUNCHER_LOG_EXPORT);
    }

    private static final int LAUNCHER_LOG_EXPORT = (int) (LauncherLog.FILES * LauncherLog.FILE_LIMIT);

    /**
     * Shows the localized explanation of an error and nothing else: the code and the raw detail go to the launcher log
     * (exported with Export Logs) and to the report a long press on the message copies.
     */
    private void reportError(String code, String detail) {
        String previousCode = lastErrorCode;
        lastErrorCode = code;
        if (playAfterRestart) {
            // A failure during a restart-then-play ends the promise: the game is not opened later by surprise.
            playAfterRestart = false;
            LauncherLog.event("play", "Play after restart dropped: error " + code);
        }
        lastErrorDetail = detail;
        for (String flow : new String[] {playFlow, serverFlow, runtimeFlow, apkFlow, appUpdateFlow, dependencyFlow, accountFlow,
                maintenanceFlow, exportFlow}) {
            LogFlow.step(flow, "error " + code + " shown");
        }
        record("ERROR " + code + " · " + ErrorHints.display(code, detail) + errorContext());
        int argument = ErrorHints.messageArgument(code, detail);
        String text = getString(ErrorHints.messageFor(code, detail), argument == 0 ? "" : getString(argument));
        // The same failure again (an automatic retry every few seconds) keeps the string on screen, so it does not shake
        // or get announced on every probe; addErrorFix compares by identity.
        boolean repeated = errorText != null && errorText == errorFixText && code.equals(previousCode) && errorText.equals(text);
        errorText = repeated ? errorText : text;
        errorFix = ErrorHints.fixFor(code, detail);
        errorFixText = errorText;
        errorReport = ErrorHints.report(code, detail, currentVersion(), android.os.Build.VERSION.SDK_INT);
        render();
    }

    /** Takes the shown error off the screen once something observed proves it is over (see ErrorHints.clearedBy). */
    private boolean clearRecoveredError(ErrorHints.Recovery recovery) {
        if (errorText == null || errorText != errorFixText || !ErrorHints.clearedBy(lastErrorCode, lastErrorDetail, recovery)) return false;
        LauncherLog.event("ui", "error " + lastErrorCode + " cleared: " + recovery);
        errorText = null;
        return true;
    }

    /** An install the system installer refused, kept by InstallResultReceiver until the launcher can show it. */
    private void showInstallFailure() {
        SharedPreferences state = getSharedPreferences("install-session", MODE_PRIVATE);
        String failure = state.getString(InstallResultReceiver.FAILURE_KEY, null);
        if (failure == null) return;
        state.edit().remove(InstallResultReceiver.FAILURE_KEY).apply();
        reportError("INSTALL_FAILED", failure);
    }

    private void startExport() {
        if (exportPhase == 1 || collectingClientLog) return;
        logFolderAskedAgain = false;
        exportFlow = LogFlow.restart(exportFlow, "export", "log folder " + (savedLogFolder() == null ? "not chosen yet" : "chosen"));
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
                    logThrowable("export", "In-app client log could not be read", exception);
                }
                byte[] result = collected;
                LogFlow.step(exportFlow, "in-app client logcat " + (result == null ? "unavailable" : LogDetail.bytes(result.length)));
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
            logDispatch("jp.cradle.link.CLIENT_LOG_RESULT", command.getStringArrayExtra("com.termux.RUN_COMMAND_ARGUMENTS"), true, null);
            collectingClientLog = true;
            LogFlow.step(exportFlow, "client log requested from Termux and Shizuku");
            armTimer("clientLog");
            ui.postDelayed(clientLogTimeout, CLIENT_LOG_TIMEOUT_MS);
            return true;
        } catch (SecurityException | IllegalStateException exception) {
            logThrowable("termux", "Client log command not sent", exception);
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
        LogFlow.step(exportFlow, "client log: " + event);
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
                    catch (IOException error) {
                        record("Client log save failed: " + error.getClass().getSimpleName());
                        logThrowable("export", "Client log could not be kept for the folder picker", error);
                    }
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
        chooseLogFolder(R.string.select_log_folder);
    }

    private void chooseLogFolder(int hint) {
        Intent choose = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
        choose.putExtra(Intent.EXTRA_LOCAL_ONLY, true);
        // Android does not let the launcher read Termux's files without this one grant, but it can open the picker
        // already inside the right folder, so the user only confirms it instead of finding it.
        choose.putExtra(DocumentsContract.EXTRA_INITIAL_URI,
            DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:Download/InfiniteLoop"));
        choose.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
        LogFlow.step(exportFlow, "asking for the log folder");
        try {
            startActivityForResult(choose, LOG_FOLDER_REQUEST);
            exportPickerOpen = true;
            Toast.makeText(this, hint, Toast.LENGTH_LONG).show();
        } catch (ActivityNotFoundException | SecurityException missing) {
            // A phone without the folder picker still gets a zip: the app's own logs and diagnostics, as after a cancel.
            record("Log folder picker unavailable: " + missing.getClass().getSimpleName());
            logThrowable("export", "Log folder picker unavailable", missing);
            logFolder = null;
            if (restoringExportCapture) exportAfterRestore = true;
            else buildZip();
        }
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
        DiagnosticsInput diagnostics = diagnosticsInput();
        LogFlow.step(exportFlow, "writing the zip; log folder " + (folder == null ? "none" : "chosen") + ", in-app client log "
            + (client == null ? "none" : LogDetail.bytes(client.length)));
        executeIfActive(executor, () -> {
            String appText = diagnosticsText(diagnostics) + launcherLogText();
            ExportCapture.delete(getCacheDir(), cacheName);
            try {
                LogZip.Result saved = LogZip.save(getContentResolver(), folder, appText, client, freshClient, captureName, group -> postIfActive(() -> {
                    exportStep = group + 2;
                    render();
                }), new Date());
                exportFlow = LogFlow.end(exportFlow, "saved " + saved.name + ", " + LogDetail.bytes(saved.size) + ", "
                    + saved.failures + " problem(s)");
                postIfActive(() -> {
                    exportResult = saved;
                    exportPhase = 2;
                    record("Logs zip written: " + saved.name);
                    render();
                });
            } catch (Exception exception) {
                logThrowable("export", "Logs zip failed", exception);
                exportFlow = LogFlow.end(exportFlow, "failed: " + LogDetail.brief(exception));
                postIfActive(() -> {
                    exportPhase = 3;
                    record("Logs zip failed: " + exception.getClass().getSimpleName());
                    render();
                });
            }
        });
    }

    /** The export's phase and finished zip, so a recreated screen still shows the result instead of the start. */
    private void restoreExportState(Bundle saved) {
        String uri = saved.getString("exportResultUri");
        String name = saved.getString("exportResultName");
        if (uri != null && name != null) {
            exportResult = new LogZip.Result(Uri.parse(uri), name, saved.getLong("exportResultSize"), saved.getInt("exportResultFailures"));
        }
        exportPickerOpen = saved.getBoolean("exportPickerOpen");
        int savedPhase = saved.getInt("exportPhase");
        exportPhase = ExportCapture.restoredPhase(savedPhase, exportResult != null, exportPickerOpen);
        exportStep = exportPhase == 0 ? 0 : saved.getInt("exportStep");
        if (exportPhase != savedPhase) {
            LauncherLog.event("export", "export phase " + savedPhase + " restored as " + exportPhase + " (the running export stopped with the old screen)");
        }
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
            logThrowable("ui", "No app opens the folder " + path, exception);
            try {
                startActivity(new Intent(DownloadManager.ACTION_VIEW_DOWNLOADS));
            } catch (ActivityNotFoundException ignored) {
                logThrowable("ui", "No downloads app either", ignored);
                Toast.makeText(this, path, Toast.LENGTH_LONG).show();
            }
        }
    }

    private void stopRelayVpn() {
        LauncherLog.event("vpn", "Relay stop requested (connected=" + vpnConnected + ", playStep=" + playStep + ", screen=" + screen + ")");
        GameProxyVpnService.disconnect();
        stopService(new Intent(this, GameProxyVpnService.class));
    }

    private void startRelayVpn() {
        relayStartPending = false;
        try {
            Intent service = new Intent(this, GameProxyVpnService.class).putExtra("gamePackage", clientPackage(selectedRegion()));
            if (startForegroundService(service) == null) throw new IllegalStateException("VPN service unavailable");
            vpnStartDeadline = SystemClock.elapsedRealtime() + 30_000;
            record("Relay start requested");
            // The relay check may be on its slow idle pace: look again soon, so the game opens as soon as the relay is up.
            ui.removeCallbacks(updateVpnButton);
            if (visible) ui.postDelayed(updateVpnButton, PollPlan.vpnRefreshMs(playStep, vpnStartDeadline));
        } catch (RuntimeException exception) {
            if (RelayStart.waitForReturn(exception, playStep)) {
                // Android 12+ refuses a foreground-service start while the launcher is in the background (the quiet retry
                // a second after a failed start, with the user gone meanwhile). Nothing is wrong with the server, so no
                // "restart the server" error: the start runs once more when the launcher is in front again.
                relayStartPending = true;
                vpnStartDeadline = 0;
                LauncherLog.event("vpn", "Relay start refused while the launcher is in the background ("
                    + exception.getClass().getSimpleName() + "): starting it again when the launcher is back");
                LogFlow.step(playFlow, "relay start waits for the launcher to be in front again");
                return;
            }
            logThrowable("vpn", "Relay VPN service could not start", exception);
            playStep = RuntimeState.playStepAfterVpnFailure(playStep);
            reportError("RELAY_DISPATCH", ErrorHints.describe(exception));
            refreshWizard();
        }
    }

    @Override
    protected void onStart() {
        super.onStart();
        LauncherLog.event("life", "onStart screen=" + screen + " depth=" + backStack.size() + " phase=" + updatePhase
            + " play=" + playStep + " start=" + deadline(startDeadline, SystemClock.elapsedRealtime())
            + " waiting=" + DISPATCHES.keySet().size() + busyFlags());
        visible = true;
        foreground = true;
        // Games installed or removed while the launcher was away are looked up again; while it shows, a broadcast says so.
        installedClientsCache = null;
        registerClientWatch();
        if (screen == Screen.ONLINE) ui.post(onlinePoll);
        TermuxResultReceiver.attach(this);
        BackgroundJobs.watch(jobWatcher);
        syncJobs();
        if (clientCdnApplying != null
                && !getSharedPreferences("termux-operations", MODE_PRIVATE).contains(CLIENT_CDN_APPLY_RESULT)) {
            clientCdnApplying = null;
        }
        if (modBusy && !getSharedPreferences("termux-operations", MODE_PRIVATE).contains("jp.cradle.link.MOD_RESULT")) {
            modBusy = false;
            modAuto = false;
            modLabelRes = R.string.apply_mods;
        }
        restoreBusyOperations();
        restoreAccountCreation();
        forgetRevokedLogFolder();
        resumeInstallAfterAllow();
        SharedPreferences setupState = getSharedPreferences("setup", MODE_PRIVATE);
        // Coming back from Termux after pasting the command: if Termux now answers, the server install starts at once,
        // as "I pasted it" would have started it, and the wizard says "Checking…" meanwhile. If it does not answer yet,
        // nothing is said; the "I pasted it" button comes back.
        assumeLastTermuxStatus(setupState);
        boolean statusSent = termuxStatusDueOnReturn(setupState) && checkTermuxStatus();
        installWhenTermuxAnswers = SetupFlow.checkPasteOnReturn(setupState.getBoolean("bootstrapOpened", false),
            setupState.getBoolean("termuxReady", false), statusSent);
        ui.removeCallbacks(pasteReturnTimeout);
        if (installWhenTermuxAnswers) {
            LauncherLog.event("wizard", "Back with the Termux command copied: asking Termux whether it ran; Checking… until it answers");
            armTimer("pasteReturn");
            ui.postDelayed(pasteReturnTimeout, BOOTSTRAP_CHECK_MS);
        }
        explainServerDrop(setupState);
        getSharedPreferences("install-session", MODE_PRIVATE).registerOnSharedPreferenceChangeListener(installStateChanged);
        officialApkState().registerOnSharedPreferenceChangeListener(installStateChanged);
        // A moment after coming back, so an installer result on its way arrives before the confirmation is shown again.
        ui.removeCallbacks(installSessionCheck);
        ui.postDelayed(installSessionCheck, 1_500);
        showInstallFailure();
        ui.removeCallbacks(apkInstallPoll);
        ui.post(apkInstallPoll);
        refreshVpnButton();
        refreshWizard();
        checkServices();
        checkUpdates(false);
        resumeProgressPolls();
        // Shizuku stops with a reboot or by hand while the launcher is away: an old "running" is asked again, so the MOD
        // button shows the Shizuku step before a command is sent rather than failing after it.
        boolean shizukuStale = SystemClock.elapsedRealtime() - shizukuCheckedAt > SHIZUKU_RECHECK_MS;
        if (shizukuRecheck || (screen == Screen.MOD && (!Boolean.TRUE.equals(shizukuRunning) || shizukuStale))) {
            shizukuRecheck = false;
            if (screen == Screen.MOD || screen == Screen.UNINSTALL) checkShizuku();
        }
        // Back from Termux or the file manager: a MOD may have been put into (or taken from) Termux's Mods folder.
        if (screen == Screen.MOD) wantModList();
        shortcutTries = 0;
        runShortcut();
    }

    @Override
    protected void onStop() {
        LauncherLog.event("life", "onStop screen=" + screen + " finishing=" + isFinishing()
            + " changingConfigurations=" + isChangingConfigurations() + busyFlags());
        commitAddress(false);
        getSharedPreferences("install-session", MODE_PRIVATE).unregisterOnSharedPreferenceChangeListener(installStateChanged);
        officialApkState().unregisterOnSharedPreferenceChangeListener(installStateChanged);
        ui.removeCallbacks(installSessionCheck);
        visible = false;
        windowFocused = false;
        lastServiceCheckAt = 0;
        // Back in front, the state is asked at the usual pace until the ports have been steady again (see stateInterval).
        portsChangedAt = 0;
        foreground = false;
        TermuxResultReceiver.detach(this);
        BackgroundJobs.unwatch(jobWatcher);
        ui.removeCallbacks(apkInstallPoll);
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        ui.removeCallbacks(onlinePoll);
        // These two send Termux commands or read the log folder: nothing of that is needed while nobody looks.
        boolean updatePolled = ui.hasCallbacks(updateProgressPoll);
        boolean filesPolled = ui.hasCallbacks(clientCdnProgressPoll);
        ui.removeCallbacks(updateProgressPoll);
        ui.removeCallbacks(clientCdnProgressPoll);
        if (updatePolled || filesPolled) {
            LauncherLog.event("life", "background: " + (updatePolled ? "server update" : "") + (updatePolled && filesPolled ? " and " : "")
                + (filesPolled ? "game files" : "") + " progress polls paused until the launcher shows again");
        }
        unregisterClientWatch();
        super.onStop();
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        LauncherLog.event("life", "saving state: screen=" + screen + " stack=" + backStack + " phase=" + updatePhase
            + " play=" + playStep + " start=" + deadline(startDeadline, SystemClock.elapsedRealtime())
            + " maintenance=" + maintenanceRequested + " mod=" + modBusy + " export=" + exportPhase);
        outState.putInt("region", selectedRegionIndex);
        outState.putBoolean("batteryInstallPending", batteryInstallPending);
        outState.putInt("batteryQuestion", batteryQuestion);
        outState.putString("pendingCdnApply", pendingCdnApply);
        outState.putString("clientCdnApplying", clientCdnApplying);
        outState.putString("clientCdnJob", clientCdnJob);
        outState.putString("clientCdnFreshRegion", clientCdnFreshRegion);
        outState.putString("pendingCdnOperation", pendingCdnOperation);
        outState.putString("clientCdnOperation", clientCdnOperation);
        outState.putString("clientAuditRegion", clientAuditRegion);
        outState.putString("clientAuditPlan", clientAuditPlan);
        outState.putLong("clientAuditBytes", clientAuditBytes);
        outState.putInt("clientAuditMissing", clientAuditMissing);
        outState.putLong("startDeadline", startDeadline);
        outState.putInt("startProgress", startProgress);
        outState.putBoolean("stopping", stopping);
        outState.putBoolean("stoppingRemote", stoppingRemote);
        outState.putBoolean("restartStackAfterStop", restartStackAfterStop);
        outState.putBoolean("playAfterRestart", playAfterRestart);
        outState.putLong("playUpdateAskedAt", playUpdateAskedAt);
        outState.putString("playUpdateTriedFor", playUpdateTriedFor);
        outState.putLong("playAfterRestartAt", playAfterRestartAt);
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
        outState.putBoolean("unFilesDone", unFilesDone);
        outState.putBoolean("freshClientLog", freshClientLog);
        outState.putString("clientLogCaptureName", clientLogCaptureName);
        outState.putString("exportCaptureCache", exportCaptureCache);
        outState.putInt("exportPhase", exportPhase);
        outState.putInt("exportStep", exportStep);
        outState.putBoolean("exportPickerOpen", exportPickerOpen);
        if (exportResult != null) {
            outState.putString("exportResultUri", exportResult.uri.toString());
            outState.putString("exportResultName", exportResult.name);
            outState.putLong("exportResultSize", exportResult.size);
            outState.putInt("exportResultFailures", exportResult.failures);
        }
        outState.putInt("playStep", playStep);
        outState.putLong("vpnStartDeadline", vpnStartDeadline);
        outState.putBoolean("relayStartPending", relayStartPending);
        outState.putBoolean("playSawStart", playSawStart);
        outState.putBoolean("modBusy", modBusy);
        outState.putBoolean("modRestoring", modRestoring);
        outState.putBoolean("modAuto", modAuto);
        outState.putBoolean("playAfterMods", playAfterMods);
        outState.putLong("playAfterModsAt", playAfterModsAt);
        if (pendingModSelection != null) {
            outState.putBoolean("pendingMod", true);
            outState.putStringArrayList("pendingModIds", new ArrayList<>(pendingModSelection.mods));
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
        LauncherLog.event("life", "onDestroy finishing=" + isFinishing() + " changingConfigurations=" + isChangingConfigurations()
            + " screen=" + screen + busyFlags());
        destroyed = true;
        if (officialPreparedSession >= 0) {
            abandonPreparedGameInstall(officialPreparedSession);
            officialApkState().edit().remove("staged").apply();
            officialPreparedSession = -1;
        }
        ui.removeCallbacks(updateProgressPoll);
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        ui.removeCallbacks(clientLogTimeout);
        ui.removeCallbacksAndMessages(null);
        executor.shutdownNow();
        updateExecutor.shutdownNow();
        accountExecutor.shutdownNow();
        onlineExecutor.shutdownNow();
        super.onDestroy();
    }
}
