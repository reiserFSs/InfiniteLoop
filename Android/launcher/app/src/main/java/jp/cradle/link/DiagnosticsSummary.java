package jp.cradle.link;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * The plain-language result of "Run diagnostics": what works, what does not, and the one thing to do next. Free of
 * Android types so the order is unit-testable; the detailed English report stays in the exported logs.
 */
final class DiagnosticsSummary {
    /** The three parts of the server as the home screen shows them: database, AscNet and relay, in that order. */
    static final int[] PART_NAMES = {R.string.chain_data, R.string.chain_game_server, R.string.chain_connection};

    enum Mark { OK, PROBLEM, INFO }

    /** The one next action, and the dialog button that does it or leads to it, if any. */
    enum Next {
        WAIT_UPDATE(R.string.diag_next_update, 0, 0, ErrorHints.Fix.NONE),
        SETUP(R.string.diag_next_setup, 0, R.string.fix_setup, ErrorHints.Fix.SETUP),
        TERMUX_SETTINGS(R.string.diag_next_termux_settings, 0, R.string.fix_termux_settings, ErrorHints.Fix.TERMUX_SETTINGS),
        INSTALL_GAME(R.string.diag_next_game, 0, R.string.home_get_game, ErrorHints.Fix.GET_GAME),
        WAIT_CHECK(R.string.diag_next_wait_check, 0, 0, ErrorHints.Fix.NONE),
        WAIT_START(R.string.diag_next_wait_start, 0, 0, ErrorHints.Fix.NONE),
        WAIT_STOP(R.string.diag_next_wait_stop, 0, 0, ErrorHints.Fix.NONE),
        PLAY(R.string.diag_next_tap, R.string.step_play, R.string.diag_open_main, ErrorHints.Fix.NONE),
        RETRY(R.string.diag_next_tap, R.string.ex_retry, R.string.diag_open_main, ErrorHints.Fix.NONE),
        START(R.string.diag_next_tap, R.string.step_play, R.string.diag_open_main, ErrorHints.Fix.NONE);

        final int text;
        /** The main screen's button label passed to {@link #text} as %1$s, or 0. */
        final int arg;
        /** The dialog's action button: {@link #fix}, or the main screen when there is no fix; 0 for OK only. */
        final int action;
        final ErrorHints.Fix fix;

        Next(int text, int arg, int action, ErrorHints.Fix fix) {
            this.text = text;
            this.arg = arg;
            this.action = action;
            this.fix = fix;
        }
    }

    static final class Line {
        final Mark mark;
        final int text;
        /** A part name passed to {@link #text} as %1$s, or 0. */
        final int part;

        Line(Mark mark, int text, int part) {
            this.mark = mark;
            this.text = text;
            this.part = part;
        }
    }

    static final class State {
        boolean termuxInstalled;
        boolean termuxDisabled;
        boolean termuxPermission;
        /** Termux has answered a command from this app. */
        boolean termuxReady;
        boolean runtimeInstalled;
        boolean clientInstalled;
        /** The game uses another server: only the connection runs on this phone. */
        boolean customServer;
        /** The port check has answered at least once. */
        boolean servicesKnown;
        /** Up state per {@link #PART_NAMES} entry. */
        boolean[] partsUp = new boolean[PART_NAMES.length];
        boolean updating;
        boolean starting;
        boolean stopping;
        /** The same three facts the home screen's main button is chosen from. */
        boolean ready;
        boolean partial;
        boolean timedOut;
    }

    final List<Line> lines;
    final Next next;

    private DiagnosticsSummary(List<Line> lines, Next next) {
        this.lines = Collections.unmodifiableList(lines);
        this.next = next;
    }

    static DiagnosticsSummary of(State state) {
        List<Line> lines = new ArrayList<>();
        Next next = null;
        if (!state.termuxInstalled) {
            lines.add(new Line(Mark.PROBLEM, R.string.diag_termux_missing, 0));
            next = Next.SETUP;
        } else if (state.termuxDisabled) {
            lines.add(new Line(Mark.PROBLEM, R.string.diag_termux_off, 0));
            next = Next.TERMUX_SETTINGS;
        } else if (!state.termuxPermission) {
            lines.add(new Line(Mark.PROBLEM, R.string.diag_termux_perm, 0));
            next = Next.SETUP;
        } else if (!state.termuxReady) {
            lines.add(new Line(Mark.PROBLEM, R.string.diag_termux_setup, 0));
            next = Next.SETUP;
        } else {
            lines.add(new Line(Mark.OK, R.string.diag_termux_ok, 0));
            if (state.runtimeInstalled) lines.add(new Line(Mark.OK, R.string.diag_server_ok, 0));
            else {
                lines.add(new Line(Mark.PROBLEM, R.string.diag_server_missing, 0));
                next = Next.SETUP;
            }
        }
        if (state.clientInstalled) lines.add(new Line(Mark.OK, R.string.diag_game_ok, 0));
        else {
            lines.add(new Line(Mark.PROBLEM, R.string.diag_game_missing, 0));
            if (next == null) next = Next.INSTALL_GAME;
        }
        boolean installed = state.termuxInstalled && !state.termuxDisabled && state.termuxPermission && state.termuxReady
            && state.runtimeInstalled;
        if (installed) {
            if (state.customServer) lines.add(new Line(Mark.INFO, R.string.diag_remote, 0));
            for (int part = state.customServer ? PART_NAMES.length - 1 : 0; part < PART_NAMES.length; part++) {
                if (!state.servicesKnown) lines.add(new Line(Mark.INFO, R.string.diag_part_unknown, PART_NAMES[part]));
                else if (state.partsUp[part]) lines.add(new Line(Mark.OK, R.string.diag_part_up, PART_NAMES[part]));
                else lines.add(new Line(Mark.PROBLEM, R.string.diag_part_down, PART_NAMES[part]));
            }
        }
        // Waiting comes first: anything else tapped now would be refused or start a second operation.
        if (state.updating) next = Next.WAIT_UPDATE;
        else if (state.starting) next = state.stopping ? Next.WAIT_STOP : Next.WAIT_START;
        else if (next == null) {
            if (!state.servicesKnown) next = Next.WAIT_CHECK;
            else if (state.ready) next = Next.PLAY;
            else if (state.timedOut || state.partial) next = Next.RETRY;
            else next = Next.START;
        }
        return new DiagnosticsSummary(lines, next);
    }
}
