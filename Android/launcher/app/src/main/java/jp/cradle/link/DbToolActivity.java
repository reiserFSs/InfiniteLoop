package jp.cradle.link;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Context;
import android.content.Intent;
import android.content.res.Configuration;
import android.database.Cursor;
import android.net.Uri;
import android.os.Bundle;
import android.provider.DocumentsContract;
import android.provider.OpenableColumns;
import android.view.Gravity;
import android.view.View;
import android.webkit.JavascriptInterface;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.Locale;
import java.util.TimeZone;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * The database tool: the server's own page in a WebView, locked to {@link DbToolLink#PAGE}, plus the two things a page
 * cannot do on a phone, saving the database to a file the player picks and loading one back. Both stream through this
 * activity (never through the page), one at a time, with the token the launcher read from the database.
 */
public final class DbToolActivity extends Activity {
    static final String EXTRA_TOKEN = "jp.cradle.link.DBTOOL_TOKEN";
    /** Set on the result when the player asked to restart the server after an import. */
    static final String EXTRA_RESTART = "jp.cradle.link.DBTOOL_RESTART";
    private static final int EXPORT_REQUEST = 1;
    private static final int IMPORT_REQUEST = 2;
    private static final int PLAYER_EXPORT_REQUEST = 3;
    private static final int PLAYER_IMPORT_REQUEST = 4;
    private static final String STATE_PENDING_IMPORT = "pendingImport";
    private static final String STATE_PLAYER_URL = "playerUrl";
    private static final int CONNECT_TIMEOUT_MS = 5000;
    private static final int EXPORT_READ_TIMEOUT_MS = 120_000;
    /** An import replaces every collection after the upload; on a slow phone that takes minutes. */
    private static final int IMPORT_READ_TIMEOUT_MS = 15 * 60_000;
    private static final int MAX_REPLY_BYTES = 64 * 1024;

    private Palette pal;
    private Widgets w;
    private FrameLayout host;
    private WebView web;
    private View stopPanel;
    private String token;
    /** Whether the tool's own page is showing, so a message can go to it rather than to a toast. */
    private boolean pageReady;
    /** A picker, a question or a transfer is open: only one at a time. */
    private final AtomicBoolean busy = new AtomicBoolean();
    private Transfer transfer;
    private AlertDialog progress;
    private AlertDialog question;
    /** The file chosen to import, waiting for the player's answer; kept if the activity is recreated. */
    private Uri pendingImport;
    /** The server address of the one player being saved or brought in while its file picker is open. */
    private String playerUrl;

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
    protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        token = getIntent().getStringExtra(EXTRA_TOKEN);
        LogDetail.event("dbtool", "screen " + (saved == null ? "opened" : "restored") + ", token " + (DbToolLink.validToken(token) ? "present" : "missing"));
        if (!DbToolLink.validToken(token)) {
            Toast.makeText(this, R.string.dbtool_unavailable, Toast.LENGTH_LONG).show();
            finish();
            return;
        }
        pal = Palette.of(this);
        w = new Widgets(this, pal);
        if (!pal.dark) {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        }
        host = new FrameLayout(this);
        host.setBackgroundColor(pal.ground);
        host.setOnApplyWindowInsetsListener((view, insets) -> {
            host.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            return insets;
        });
        web = new WebView(this);
        web.setBackgroundColor(pal.ground);
        WebSettings settings = web.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true); // the page keeps the token in sessionStorage
        settings.setAllowFileAccess(false);
        settings.setAllowContentAccess(false);
        settings.setAllowFileAccessFromFileURLs(false);
        settings.setAllowUniversalAccessFromFileURLs(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        settings.setGeolocationEnabled(false);
        settings.setSupportMultipleWindows(false);
        settings.setJavaScriptCanOpenWindowsAutomatically(false);
        // The page revalidates itself and names its files by version, so the cache never shows an old page.
        settings.setCacheMode(WebSettings.LOAD_DEFAULT);
        web.setWebViewClient(new Client());
        web.setWebChromeClient(new WebChromeClient()); // the page's alert() and confirm() show as dialogs
        web.setDownloadListener((url, agent, disposition, type, length) -> LogDetail.event("dbtool", "download link ignored"));
        web.addJavascriptInterface(new Bridge(), "CradleHost");
        host.addView(web, new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.MATCH));
        setContentView(host);
        host.requestApplyInsets();
        String pending = saved == null ? null : saved.getString(STATE_PENDING_IMPORT);
        playerUrl = saved == null ? null : saved.getString(STATE_PLAYER_URL);
        web.loadUrl(DbToolLink.pageUrl(token, pal.asc ? "asc" : pal.dark ? "dark" : "light"));
        if (pending != null) confirmImport(Uri.parse(pending));
    }

    @Override
    protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        if (pendingImport != null) state.putString(STATE_PENDING_IMPORT, pendingImport.toString());
        if (playerUrl != null) state.putString(STATE_PLAYER_URL, playerUrl);
    }

    @Override
    public void onBackPressed() {
        if (transfer != null) {
            Toast.makeText(this, R.string.dbtool_busy, Toast.LENGTH_SHORT).show();
            return;
        }
        if (web != null && stopPanel == null && web.canGoBack()) web.goBack();
        else super.onBackPressed();
    }

    @Override
    protected void onDestroy() {
        Transfer running = transfer;
        if (running != null) running.cancel();
        dismiss(progress);
        dismiss(question);
        if (web != null) {
            if (web.getParent() != null) ((FrameLayout) web.getParent()).removeView(web);
            web.destroy();
            web = null;
        }
        super.onDestroy();
    }

    /** What the page may call; every call checks that the page showing is the tool itself. */
    public final class Bridge {
        @JavascriptInterface
        public void exportDb() {
            runOnUiThread(() -> {
                if (fromTool("export")) startExport();
            });
        }

        @JavascriptInterface
        public void importDb() {
            runOnUiThread(() -> {
                if (fromTool("import")) startImport();
            });
        }

        /** Saves one player's data to a file the player picks. */
        @JavascriptInterface
        public void exportPlayer(String uid) {
            runOnUiThread(() -> {
                if (fromTool("player export")) startPlayerExport(uid);
            });
        }

        /** Brings in one player from a file: as a new player ({@code new}) or over player {@code target} ({@code replace}). */
        @JavascriptInterface
        public void importPlayer(String mode, String target, String username) {
            runOnUiThread(() -> {
                if (fromTool("player import")) startPlayerImport(mode, target, username);
            });
        }

        /** After a backup was restored on the page itself: offer the same restart as after an import. */
        @JavascriptInterface
        public void offerRestart() {
            runOnUiThread(() -> {
                if (fromTool("restart")) DbToolActivity.this.offerRestart(R.string.dbtool_restart_message);
            });
        }
    }

    private boolean fromTool(String action) {
        if (web == null || isFinishing() || isDestroyed()) return false;
        boolean inside = DbToolLink.inside(web.getUrl());
        if (!inside) LogDetail.event("dbtool", action + " refused: the page showing is not the tool");
        return inside;
    }

    private boolean begin() {
        if (busy.compareAndSet(false, true)) return true;
        Toast.makeText(this, R.string.dbtool_busy, Toast.LENGTH_SHORT).show();
        return false;
    }

    private void startExport() {
        if (!begin()) return;
        Intent pick = new Intent(Intent.ACTION_CREATE_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("application/octet-stream")
            .putExtra(Intent.EXTRA_TITLE, DbToolLink.exportName(System.currentTimeMillis(), TimeZone.getDefault()));
        try {
            startActivityForResult(pick, EXPORT_REQUEST);
        } catch (ActivityNotFoundException error) {
            busy.set(false);
            LogDetail.event("dbtool", "no app to create a file");
            report(getString(R.string.dbtool_err_file));
        }
    }

    private void startPlayerExport(String uid) {
        String url = DbToolLink.playerExportUrl(uid);
        if (url == null) {
            LogDetail.event("dbtool", "player export refused: bad uid");
            return;
        }
        if (!begin()) return;
        playerUrl = url;
        Intent pick = new Intent(Intent.ACTION_CREATE_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("application/octet-stream")
            .putExtra(Intent.EXTRA_TITLE, DbToolLink.playerExportName(uid, System.currentTimeMillis(), TimeZone.getDefault()));
        pickFile(pick, PLAYER_EXPORT_REQUEST);
    }

    private void startPlayerImport(String mode, String target, String username) {
        String url = DbToolLink.playerImportUrl(mode, target, username);
        if (url == null) {
            LogDetail.event("dbtool", "player import refused: bad request");
            return;
        }
        if (!begin()) return;
        playerUrl = url;
        pickFile(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"), PLAYER_IMPORT_REQUEST);
    }

    private void pickFile(Intent pick, int request) {
        try {
            startActivityForResult(pick, request);
        } catch (ActivityNotFoundException error) {
            busy.set(false);
            playerUrl = null;
            LogDetail.event("dbtool", "no app to pick a file");
            report(getString(R.string.dbtool_err_file));
        }
    }

    private void startImport() {
        if (!begin()) return;
        // The archive has no registered type, so any file can be picked; the server checks it before anything changes.
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*");
        try {
            startActivityForResult(pick, IMPORT_REQUEST);
        } catch (ActivityNotFoundException error) {
            busy.set(false);
            LogDetail.event("dbtool", "no app to open a file");
            report(getString(R.string.dbtool_err_file));
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == PLAYER_EXPORT_REQUEST || requestCode == PLAYER_IMPORT_REQUEST) {
            Uri file = resultCode == RESULT_OK && data != null ? data.getData() : null;
            String url = playerUrl;
            playerUrl = null;
            LogDetail.event("dbtool", "player file " + (file != null ? "chosen" : "not chosen"));
            if (web == null) return;
            if (file == null || url == null) {
                busy.set(false);
                return;
            }
            run(new Transfer(requestCode == PLAYER_IMPORT_REQUEST, file, url, true));
            return;
        }
        if (requestCode != EXPORT_REQUEST && requestCode != IMPORT_REQUEST) return;
        Uri file = resultCode == RESULT_OK && data != null ? data.getData() : null;
        LogDetail.event("dbtool", (requestCode == EXPORT_REQUEST ? "export" : "import") + " file " + (file != null ? "chosen" : "not chosen"));
        if (web == null) return; // finished in onCreate
        if (file == null) {
            busy.set(false);
            return;
        }
        if (requestCode == EXPORT_REQUEST) run(new Transfer(false, file));
        else confirmImport(file);
    }

    private void confirmImport(Uri file) {
        dismiss(question);
        busy.set(true);
        pendingImport = file;
        question = new AlertDialog.Builder(this, dialogTheme())
            .setTitle(R.string.dbtool_import_title)
            .setMessage(R.string.dbtool_import_message)
            .setPositiveButton(R.string.dbtool_import_go, (dialog, which) -> {
                pendingImport = null;
                run(new Transfer(true, file));
            })
            .setNegativeButton(R.string.cancel, null)
            .setOnCancelListener(dialog -> pendingImport = null)
            .create();
        question.setOnDismissListener(dialog -> {
            // Cancel, back or a tap outside: nothing was sent, and the next step can be taken.
            if (pendingImport != null || transfer == null) {
                pendingImport = null;
                if (transfer == null) busy.set(false);
            }
        });
        question.show();
    }

    private void run(Transfer job) {
        busy.set(true);
        transfer = job;
        dismiss(progress);
        AlertDialog.Builder builder = new AlertDialog.Builder(this, dialogTheme())
            .setMessage(job.upload ? R.string.dbtool_loading : R.string.dbtool_saving)
            .setCancelable(false);
        // Saving can stop at any point; once a file is sent the server may already be replacing data, so that cannot.
        if (!job.upload) builder.setNegativeButton(R.string.cancel, (dialog, which) -> job.cancel());
        progress = builder.create();
        progress.show();
        Thread thread = new Thread(job, job.upload ? "dbtool-import" : "dbtool-export");
        thread.setDaemon(true);
        thread.start();
    }

    /** Called on the UI thread when a transfer ends. {@code body} is the server's reply to a successful import. */
    private void finished(Transfer job, DbToolLink.Failure failure, String body) {
        if (transfer == job) transfer = null;
        busy.set(false);
        dismiss(progress);
        progress = null;
        if (isFinishing() || isDestroyed()) return;
        if (web == null) {
            // The page's process ended during the transfer. A finished import still needs its restart.
            if (failure == null && job.upload) offerRestart(R.string.dbtool_restart_message);
            else finish();
            return;
        }
        if (job.cancelled) {
            LogDetail.event("dbtool", "export cancelled");
            return;
        }
        if (job.player && (job.upload || failure != null)) {
            // The page says what came of it in its own words (a new player, a name already used, a wrong file).
            DbToolLink.Failure shown = failure;
            if (pageReady && body != null && !body.isEmpty()) {
                web.evaluateJavascript(DbToolLink.playerResultScript(body), value -> {
                    if (!DbToolLink.pageHandled(value) && shown != null) report(getString(message(shown)));
                });
            } else if (shown != null) report(getString(message(shown)));
            return;
        }
        if (failure == null && !job.upload) {
            Toast.makeText(this, R.string.dbtool_saved, Toast.LENGTH_LONG).show();
            return;
        }
        if (failure == null) {
            boolean restart = DbToolLink.restartRequired(body);
            if (pageReady) web.evaluateJavascript(DbToolLink.importedScript(body), value -> {
                if (restart) offerRestart(R.string.dbtool_restart_message);
            });
            else if (restart) offerRestart(R.string.dbtool_restart_message);
            return;
        }
        if (failure == DbToolLink.Failure.RESTART_FIRST) {
            offerRestart(R.string.dbtool_err_restart_first);
            return;
        }
        report(getString(message(failure)));
    }

    private static int message(DbToolLink.Failure failure) {
        switch (failure) {
            case GAME_ONLINE: return R.string.dbtool_err_game_online;
            case RESTART_FIRST: return R.string.dbtool_err_restart_first;
            case BAD_FILE: return R.string.dbtool_err_bad_file;
            case TOO_LARGE: return R.string.dbtool_err_too_large;
            case REOPEN: return R.string.dbtool_err_reopen;
            case UNAVAILABLE: return R.string.dbtool_unavailable;
            case OFFLINE: return R.string.dbtool_err_offline;
            case FILE: return R.string.dbtool_err_file;
            default: return R.string.dbtool_err_failed;
        }
    }

    /** The one way to use the new data: the launcher restarts the server when this screen closes. */
    private void offerRestart(int message) {
        if (isFinishing() || isDestroyed()) return;
        dismiss(question);
        question = new AlertDialog.Builder(this, dialogTheme())
            .setTitle(R.string.dbtool_restart_title)
            .setMessage(message)
            .setPositiveButton(R.string.dbtool_restart_now, (dialog, which) -> {
                LogDetail.event("dbtool", "restart asked for after import");
                setResult(RESULT_OK, new Intent().putExtra(EXTRA_RESTART, true));
                finish();
            })
            .setNegativeButton(R.string.dbtool_later, (dialog, which) -> {
                Toast.makeText(this, R.string.dbtool_restart_manual, Toast.LENGTH_LONG).show();
                if (web == null) finish();
            })
            .create();
        question.show();
    }

    /** Shows {@code message} on the page when it is there, otherwise as a toast. */
    private void report(String message) {
        if (web != null && pageReady) {
            web.evaluateJavascript(DbToolLink.failedScript(message), value -> {
                if (!DbToolLink.pageHandled(value)) Toast.makeText(this, message, Toast.LENGTH_LONG).show();
            });
        } else {
            Toast.makeText(this, message, Toast.LENGTH_LONG).show();
        }
    }

    /** In place of a broken page: what happened and the one thing to do, with a retry. */
    private void showStop(int message) {
        if (web == null || isFinishing() || isDestroyed()) return;
        pageReady = false;
        web.setVisibility(View.INVISIBLE);
        if (stopPanel != null) host.removeView(stopPanel);
        LinearLayout panel = w.column();
        panel.setGravity(Gravity.CENTER);
        panel.setPadding(w.dp(24), w.dp(24), w.dp(24), w.dp(24));
        TextView text = w.paragraph(getString(message), pal.ink);
        text.setGravity(Gravity.CENTER);
        panel.addView(text, w.params(Widgets.MATCH, Widgets.WRAP));
        panel.addView(w.wide(UiKit.PRIMARY, getString(R.string.dbtool_retry), this::retry), w.params(Widgets.MATCH, Widgets.WRAP, 20, 0));
        panel.addView(w.wide(UiKit.OUTLINE, getString(R.string.dbtool_close), this::finish), w.params(Widgets.MATCH, Widgets.WRAP, 10, 0));
        stopPanel = panel;
        host.addView(panel, new FrameLayout.LayoutParams(Widgets.MATCH, Widgets.MATCH));
    }

    private void retry() {
        if (web == null) return;
        if (stopPanel != null) host.removeView(stopPanel);
        stopPanel = null;
        web.setVisibility(View.VISIBLE);
        web.loadUrl(DbToolLink.pageUrl(token, pal.asc ? "asc" : pal.dark ? "dark" : "light"));
    }

    private int dialogTheme() {
        return pal.dark ? android.R.style.Theme_Material_Dialog_Alert : android.R.style.Theme_Material_Light_Dialog_Alert;
    }

    private static void dismiss(AlertDialog dialog) {
        if (dialog != null && dialog.isShowing()) dialog.dismiss();
    }

    private void openOutside(Uri address) {
        try {
            startActivity(new Intent(Intent.ACTION_VIEW, address).addCategory(Intent.CATEGORY_BROWSABLE));
        } catch (ActivityNotFoundException error) {
            LogDetail.event("dbtool", "no browser for an outside link");
        }
    }

    private final class Client extends WebViewClient {
        @Override
        public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
            Uri address = request.getUrl();
            switch (DbToolLink.navigation(address.toString())) {
                case ALLOW:
                    return false;
                case EXTERNAL:
                    // Only a link the player tapped leaves the app; a page cannot send them away on its own.
                    if (request.hasGesture()) openOutside(address);
                    return true;
                default:
                    LogDetail.event("dbtool", "navigation blocked (" + address.getScheme() + ")");
                    return true;
            }
        }

        @Override
        public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
            if (DbToolLink.inside(request.getUrl().toString())) return null;
            return new WebResourceResponse("text/plain", "utf-8", 403, "Forbidden", Collections.emptyMap(),
                new ByteArrayInputStream(new byte[0]));
        }

        @Override
        public void onPageFinished(WebView view, String url) {
            pageReady = stopPanel == null && DbToolLink.inside(url);
        }

        @Override
        public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
            if (!request.isForMainFrame()) return;
            LogDetail.event("dbtool", "page failed to load: error " + error.getErrorCode());
            showStop(R.string.dbtool_err_offline);
        }

        @Override
        public void onReceivedHttpError(WebView view, WebResourceRequest request, WebResourceResponse response) {
            if (!request.isForMainFrame()) return;
            int status = response.getStatusCode();
            LogDetail.event("dbtool", "page answered HTTP " + status);
            showStop(status == 404 ? R.string.dbtool_unavailable : R.string.dbtool_err_offline);
        }

        @Override
        public boolean onRenderProcessGone(WebView view, RenderProcessGoneDetail detail) {
            LogDetail.event("dbtool", "page process ended" + (detail.didCrash() ? " (crashed)" : " (reclaimed)"));
            // This WebView cannot be used again; the screen closes and the launcher stays as it was.
            if (web == view) {
                if (view.getParent() != null) ((FrameLayout) view.getParent()).removeView(view);
                view.destroy();
                web = null;
            }
            Transfer running = transfer;
            if (running == null || running.cancelled) {
                Toast.makeText(DbToolActivity.this, R.string.dbtool_err_failed, Toast.LENGTH_LONG).show();
                finish();
            }
            return true;
        }
    }

    /** One export or import, run on its own thread; ends with {@link #finished} on the UI thread. */
    private final class Transfer implements Runnable {
        final boolean upload;
        final Uri file;
        /** The server address: the whole database, or one player. */
        final String url;
        final boolean player;
        volatile boolean cancelled;
        private volatile HttpURLConnection connection;
        /** An export refusal's reply, so the page can say why. */
        private volatile String lastReply;
        /** The export file was opened for writing: what it held before is gone. */
        private volatile boolean opened;

        Transfer(boolean upload, Uri file) {
            this(upload, file, upload ? DbToolLink.IMPORT : DbToolLink.EXPORT, false);
        }

        Transfer(boolean upload, Uri file, String url, boolean player) {
            this.upload = upload;
            this.file = file;
            this.url = url;
            this.player = player;
        }

        void cancel() {
            cancelled = true;
            HttpURLConnection open = connection;
            if (open != null) open.disconnect();
        }

        @Override
        public void run() {
            long started = LogDetail.now();
            DbToolLink.Failure failure;
            String body = null;
            String[] reply = new String[1];
            try {
                failure = upload ? upload(reply) : download();
                body = reply[0] != null ? reply[0] : lastReply;
            } catch (RuntimeException error) {
                LogDetail.event("dbtool", (upload ? "import" : "export") + " failed: " + LogDetail.brief(error));
                failure = DbToolLink.Failure.FAILED;
            } finally {
                HttpURLConnection open = connection;
                if (open != null) open.disconnect();
            }
            if (!upload && (failure != null || cancelled)) {
                if (ExportTarget.removeAfterFailure(opened, opened ? -1 : sizeOf(file))) deletePartial();
                else LogDetail.event("dbtool", "export stopped before writing: the chosen file was left as it was");
            }
            LogDetail.event("dbtool", (upload ? "import" : "export") + (cancelled ? " cancelled" : failure == null ? " done" : " failed: " + failure)
                + " in " + (LogDetail.now() - started) + " ms");
            DbToolLink.Failure result = failure;
            String text = body;
            runOnUiThread(() -> finished(this, result, text));
        }

        private HttpURLConnection open(String url, String method, int readTimeout) throws IOException {
            HttpURLConnection open = (HttpURLConnection) URI.create(url).toURL().openConnection();
            open.setInstanceFollowRedirects(false);
            open.setUseCaches(false);
            open.setConnectTimeout(CONNECT_TIMEOUT_MS);
            open.setReadTimeout(readTimeout);
            open.setRequestMethod(method);
            open.setRequestProperty("Authorization", "Bearer " + token);
            open.setRequestProperty("Accept-Encoding", "identity");
            connection = open;
            if (cancelled) open.disconnect();
            return open;
        }

        private DbToolLink.Failure download() {
            HttpURLConnection http;
            int status;
            try {
                http = open(url, "GET", EXPORT_READ_TIMEOUT_MS);
                status = http.getResponseCode();
            } catch (IOException error) {
                return network(error);
            }
            if (status != 200) {
                String reply = readReply(http, true);
                LogDetail.event("dbtool", "export answered HTTP " + status + " (" + DbToolLink.errorCode(reply) + ")");
                lastReply = reply;
                return DbToolLink.failure(status, reply);
            }
            long expected = http.getContentLengthLong();
            long written = 0;
            OutputStream out;
            try {
                out = ExportTarget.open(mode -> getContentResolver().openOutputStream(file, mode));
            } catch (IOException | SecurityException | IllegalArgumentException | UnsupportedOperationException error) {
                LogDetail.event("dbtool", "export file could not be opened: " + LogDetail.brief(error));
                return DbToolLink.Failure.FILE;
            }
            if (out == null) return DbToolLink.Failure.FILE;
            opened = true;
            InputStream reply;
            try {
                reply = http.getInputStream();
            } catch (IOException error) {
                try { out.close(); } catch (IOException ignored) { /* the partial file is removed next */ }
                return network(error);
            }
            try (OutputStream target = out; InputStream in = reply) {
                byte[] buffer = new byte[1 << 16];
                while (true) {
                    int read;
                    try {
                        read = in.read(buffer);
                    } catch (IOException error) {
                        return network(error);
                    }
                    if (read < 0) break;
                    if (cancelled) return DbToolLink.Failure.FAILED;
                    try {
                        target.write(buffer, 0, read);
                    } catch (IOException error) {
                        LogDetail.event("dbtool", "export file write failed after " + written + " bytes: " + LogDetail.brief(error));
                        return DbToolLink.Failure.FILE;
                    }
                    written += read;
                }
            } catch (IOException error) {
                // Opening the reply or closing (flushing) the file.
                LogDetail.event("dbtool", "export stream failed after " + written + " bytes: " + LogDetail.brief(error));
                return cancelled ? DbToolLink.Failure.FAILED : DbToolLink.Failure.FILE;
            }
            if (expected >= 0 && written != expected) {
                LogDetail.event("dbtool", "export ended early: " + written + " of " + expected + " bytes");
                return DbToolLink.Failure.OFFLINE;
            }
            LogDetail.event("dbtool", "export wrote " + written + " bytes");
            return null;
        }

        private DbToolLink.Failure upload(String[] reply) {
            long size = sizeOf(file);
            if (DbToolLink.tooLargeToImport(size)) {
                LogDetail.event("dbtool", "import file is too large: " + size + " bytes");
                return DbToolLink.Failure.TOO_LARGE;
            }
            InputStream source;
            try {
                source = getContentResolver().openInputStream(file);
            } catch (IOException | SecurityException | IllegalArgumentException error) {
                LogDetail.event("dbtool", "import file could not be opened: " + LogDetail.brief(error));
                return DbToolLink.Failure.FILE;
            }
            if (source == null) return DbToolLink.Failure.FILE;
            HttpURLConnection http = null;
            long sent = 0;
            boolean sendFailed = false;
            try (InputStream in = source) {
                try {
                    http = open(url, "POST", IMPORT_READ_TIMEOUT_MS);
                    http.setDoOutput(true);
                    http.setRequestProperty("Content-Type", "application/octet-stream");
                    if (size >= 0) http.setFixedLengthStreamingMode(size);
                    else http.setChunkedStreamingMode(1 << 16);
                } catch (IOException error) {
                    return network(error);
                }
                try (OutputStream out = http.getOutputStream()) {
                    byte[] buffer = new byte[1 << 16];
                    while (true) {
                        int read;
                        try {
                            read = in.read(buffer);
                        } catch (IOException error) {
                            LogDetail.event("dbtool", "import file read failed after " + sent + " bytes: " + LogDetail.brief(error));
                            return DbToolLink.Failure.FILE;
                        }
                        if (read < 0) break;
                        if (cancelled) return DbToolLink.Failure.FAILED;
                        out.write(buffer, 0, read);
                        sent += read;
                    }
                } catch (IOException error) {
                    // The server may have stopped reading because it already refused the file: its reply says why.
                    LogDetail.event("dbtool", "import send stopped after " + sent + " bytes: " + LogDetail.brief(error));
                    sendFailed = true;
                }
            } catch (IOException error) {
                LogDetail.event("dbtool", "import file close failed: " + LogDetail.brief(error));
            }
            if (size >= 0 && !sendFailed && sent != size) {
                LogDetail.event("dbtool", "import file changed while sending: " + sent + " of " + size + " bytes");
                return DbToolLink.Failure.FILE;
            }
            if (http == null) return DbToolLink.Failure.FAILED;
            int status;
            try {
                status = http.getResponseCode();
            } catch (IOException error) {
                return network(error);
            }
            String text = readReply(http, status != 200);
            reply[0] = text;
            if (DbToolLink.imported(status, text)) {
                LogDetail.event("dbtool", "import accepted after sending " + sent + " bytes");
                reply[0] = text;
                return null;
            }
            LogDetail.event("dbtool", "import answered HTTP " + status + " (" + DbToolLink.errorCode(text) + ")");
            return DbToolLink.failure(status, text);
        }

        private DbToolLink.Failure network(IOException error) {
            LogDetail.event("dbtool", (upload ? "import" : "export") + " connection failed: " + LogDetail.brief(error));
            // Refused, timed out or cut off: the server is not answering; nothing else on this port could have.
            return cancelled ? DbToolLink.Failure.FAILED : DbToolLink.Failure.OFFLINE;
        }

        private String readReply(HttpURLConnection http, boolean error) {
            ByteArrayOutputStream bytes = new ByteArrayOutputStream();
            try (InputStream in = error ? http.getErrorStream() : http.getInputStream()) {
                if (in == null) return "";
                byte[] buffer = new byte[8192];
                int read;
                while ((read = in.read(buffer)) > 0 && bytes.size() < MAX_REPLY_BYTES) bytes.write(buffer, 0, read);
            } catch (IOException error2) {
                LogDetail.event("dbtool", "reply could not be read: " + LogDetail.brief(error2));
            }
            return new String(bytes.toByteArray(), StandardCharsets.UTF_8);
        }

        private void deletePartial() {
            try {
                if (DocumentsContract.deleteDocument(getContentResolver(), file)) LogDetail.event("dbtool", "unfinished export file removed");
            } catch (Exception error) {
                LogDetail.event("dbtool", "unfinished export file left: " + LogDetail.brief(error));
            }
        }
    }

    /** The picked file's size, or -1 when the provider does not say. */
    private long sizeOf(Uri file) {
        try (Cursor cursor = getContentResolver().query(file, new String[] {OpenableColumns.SIZE}, null, null, null)) {
            if (cursor != null && cursor.moveToFirst() && !cursor.isNull(0)) return cursor.getLong(0);
        } catch (RuntimeException error) {
            LogDetail.event("dbtool", "file size unknown: " + LogDetail.brief(error));
        }
        return -1;
    }
}
