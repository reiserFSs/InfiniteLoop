package jp.cradle.link;

import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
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
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;
import android.widget.Toast;

import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.ArrayDeque;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final int VPN_REQUEST = 10;
    private static final int TERMUX_PERMISSION_REQUEST = 11;
    private static final int TERMUX_STOP_PERMISSION_REQUEST = 12;
    private static final int LOG_FOLDER_REQUEST = 13;
    private static final int EXPORT_LOG_REQUEST = 14;
    private static final String TERMUX_PACKAGE = "com.termux";
    private static final String TERMUX_RUN_PERMISSION = "com.termux.permission.RUN_COMMAND";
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
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final Runnable probe = this::checkServices;
    private final Runnable updateVpnButton = this::refreshVpnButton;
    private TextView clientState;
    private TextView state;
    private TextView serviceState;
    private TextView errorState;
    private ProgressBar progress;
    private Button start;
    private Button vpn;
    private int selectedRegionIndex = 1;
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
        }
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(48, 56, 48, 48);
        root.setGravity(Gravity.CENTER_HORIZONTAL);

        TextView title = text("Infinite Loop", 28);
        root.addView(title);
        Spinner regionSelector = new Spinner(this);
        String[] labels = new String[REGIONS.length];
        for (int index = 0; index < REGIONS.length; index++) labels[index] = REGIONS[index].name;
        regionSelector.setAdapter(new ArrayAdapter<>(this, android.R.layout.simple_spinner_dropdown_item, labels));
        regionSelector.setSelection(selectedRegionIndex);
        regionSelector.setOnItemSelectedListener(new android.widget.AdapterView.OnItemSelectedListener() {
            @Override public void onItemSelected(android.widget.AdapterView<?> parent, View view, int position, long id) {
                selectedRegionIndex = position;
                if (clientState != null) updateClientState();
            }
            @Override public void onNothingSelected(android.widget.AdapterView<?> parent) { }
        });
        root.addView(regionSelector);
        clientState = text("", 16);
        root.addView(clientState);
        state = text("Checking…", 16);
        root.addView(state);
        progress = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        progress.setMax(SERVICE_PORTS.length);
        root.addView(progress, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT,
            LinearLayout.LayoutParams.WRAP_CONTENT));
        serviceState = text("", 16);
        root.addView(serviceState);
        errorState = text("", 14);
        errorState.setVisibility(View.GONE);
        root.addView(errorState);

        start = new Button(this);
        start.setText("Start Server");
        start.setEnabled(false);
        start.setOnClickListener(view -> runTermuxStack(onlineServices > 0));
        root.addView(start);

        Button check = new Button(this);
        check.setText("Refresh");
        check.setOnClickListener(view -> checkServices());
        root.addView(check);

        vpn = new Button(this);
        vpn.setVisibility(View.GONE);
        vpn.setOnClickListener(view -> {
            if (GameProxyVpnService.isConnected()) {
                GameProxyVpnService.disconnect();
            } else {
                prepareVpn();
            }
        });
        root.addView(vpn);

        Button exportLogs = new Button(this);
        exportLogs.setText("Export Logs");
        exportLogs.setOnClickListener(view -> chooseLogExport());
        root.addView(exportLogs);

        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.addView(root);
        setContentView(scroll);
        updateClientState();
    }

    private TextView text(String value, int size) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setPadding(0, 18, 0, 18);
        return view;
    }

    private void updateClientState() {
        clientState.setText(installed(selectedRegion().packageName) ? "Client installed" : "Client missing");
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
        boolean ready = online == total;
        boolean finished = startDeadline != 0 && (stopping ? online == 0 : ready);
        boolean timedOut = startDeadline != 0 && !finished && SystemClock.elapsedRealtime() >= startDeadline;
        if (timedOut) {
            reportError(stopping ? "SERVER_STOP_TIMEOUT" : "SERVER_START_TIMEOUT", details.replace('\n', ';'));
        }
        if (finished || timedOut) startDeadline = 0;
        String label = timedOut ? "Timed out" : startDeadline != 0 ? (stopping ? "Stopping…" : "Starting…")
            : ready ? "Running" : online == 0 ? "Stopped" : "Services";
        state.setText(label + " · " + online + "/" + total + " online");
        serviceState.setText(details);
        progress.setProgress(online);
        refreshServerButton();
        if (startDeadline != 0) ui.postDelayed(probe, PROBE_INTERVAL_MS);
    }

    private void refreshServerButton() {
        start.setEnabled(startDeadline == 0);
        start.setText(startDeadline != 0 ? (stopping ? "Stopping…" : "Starting…")
            : onlineServices > 0 ? "Stop Server" : "Start Server");
    }

    private void refreshVpnButton() {
        String failure = GameProxyVpnService.takeError();
        if (failure != null) reportError("VPN", failure);
        boolean connected = GameProxyVpnService.isConnected();
        if (vpnConnected != connected) record(connected ? "VPN connected" : "VPN stopped");
        vpnConnected = connected;
        vpn.setText(connected ? "Stop VPN" : "Start VPN");
        vpn.setVisibility(connected || relayAvailable ? View.VISIBLE : View.GONE);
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
            state.setText(stopping ? "Stopping…" : "Starting…");
            checkServices();
        } catch (SecurityException exception) {
            reportError("TERMUX_PERMISSION", exception.getClass().getSimpleName());
        } catch (IllegalStateException exception) {
            reportError("TERMUX_START_BLOCKED", exception.getClass().getSimpleName());
        }
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if ((requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) && grantResults.length == 1
            && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            runTermuxStack(requestCode == TERMUX_STOP_PERMISSION_REQUEST);
        } else if (requestCode == TERMUX_PERMISSION_REQUEST || requestCode == TERMUX_STOP_PERMISSION_REQUEST) {
            reportError("TERMUX_PERMISSION", "Permission not granted");
        }
    }

    private void prepareVpn() {
        RegionProfile region = selectedRegion();
        if (!installed(region.packageName)) {
            Toast.makeText(this, region.name + " client not found", Toast.LENGTH_SHORT).show();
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
            record("VPN permission not granted");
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
            String entries = String.join("\n", recentLog);
            executor.execute(() -> {
                String result = LogExport.write(getContentResolver(), destination, folder, entries);
                ui.post(() -> Toast.makeText(this, result, Toast.LENGTH_SHORT).show());
            });
        }
    }

    private void record(String event) {
        if (recentLog.size() >= 100) recentLog.removeFirst();
        recentLog.addLast(new java.util.Date() + "  " + event);
    }

    private void reportError(String code, String detail) {
        String message = code + " · " + detail;
        record("ERROR " + message);
        errorState.setText(message);
        errorState.setVisibility(View.VISIBLE);
    }

    private void chooseLogExport() {
        String savedFolder = getPreferences(MODE_PRIVATE).getString("serverLogFolder", null);
        logFolder = savedFolder == null ? null : Uri.parse(savedFolder);
        if (logFolder == null) {
            Toast.makeText(this, "Select Downloads / InfiniteLoop for server logs", Toast.LENGTH_LONG).show();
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
            startForegroundService(new Intent(this, GameProxyVpnService.class).putExtra("gamePackage", selectedRegion().packageName));
            record("VPN start requested");
        } catch (RuntimeException exception) {
            reportError("VPN_DISPATCH", exception.getClass().getSimpleName());
        }
    }

    @Override
    protected void onStart() {
        super.onStart();
        visible = true;
        refreshVpnButton();
        checkServices();
    }

    @Override
    protected void onStop() {
        visible = false;
        ui.removeCallbacks(probe);
        ui.removeCallbacks(updateVpnButton);
        super.onStop();
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        outState.putInt("region", selectedRegionIndex);
        outState.putLong("startDeadline", startDeadline);
        outState.putBoolean("stopping", stopping);
        super.onSaveInstanceState(outState);
    }

    @Override
    protected void onDestroy() {
        executor.shutdownNow();
        super.onDestroy();
    }
}
