package jp.cradle.link;

import android.content.Context;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.StateListDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

final class Widgets {
    /** Shared by every screen: a double tap anywhere in the launcher runs once. */
    static final TapGuard TAPS = new TapGuard();

    static final int MATCH = ViewGroup.LayoutParams.MATCH_PARENT;
    static final int WRAP = ViewGroup.LayoutParams.WRAP_CONTENT;

    /** The side margin of every screen's content: cards, rows, sections and action blocks line up on it. */
    static final int EDGE_DP = 20;
    /** The widest a row's trailing button or label may get, so the row's title keeps room on a narrow screen. */
    static final int TRAILING_MAX_DP = 180;

    final Context context;
    final Palette palette;

    Widgets(Context context, Palette palette) {
        this.context = context;
        this.palette = palette;
    }

    int dp(float value) {
        return UiKit.dp(context, value);
    }

    LinearLayout.LayoutParams params(int width, int height) {
        return new LinearLayout.LayoutParams(width, height);
    }

    LinearLayout.LayoutParams params(int width, int height, float top, float bottom) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(width, height);
        params.topMargin = dp(top);
        params.bottomMargin = dp(bottom);
        return params;
    }

    LinearLayout column() {
        LinearLayout layout = new LinearLayout(context);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    TextView text(CharSequence value, float sp, int color) {
        return UiKit.text(context, value, sp, color);
    }

    TextView headline(CharSequence value) {
        TextView view = text(value, 28, palette.ink);
        view.setTypeface(UiKit.display(palette));
        view.setLineSpacing(0, 1.1f);
        view.setAccessibilityHeading(true);
        return view;
    }

    TextView mono(CharSequence value, float sp, int color) {
        TextView view = text(value, sp, color);
        view.setTypeface(Typeface.MONOSPACE);
        return view;
    }

    View space(float height) {
        View view = new View(context);
        view.setLayoutParams(params(MATCH, dp(height)));
        return view;
    }

    View divider() {
        return UiKit.divider(context, palette.rule);
    }

    View pressable(View view, Runnable click) {
        StateListDrawable background = new StateListDrawable();
        background.addState(new int[] {android.R.attr.state_pressed}, new ColorDrawable(UiKit.blend(palette.ground, palette.ink, 0.08f)));
        background.addState(new int[] {}, new ColorDrawable(Color.TRANSPARENT));
        view.setBackground(background);
        view.setClickable(true);
        view.setFocusable(true);
        view.setOnClickListener(v -> { if (TAPS.accept(android.os.SystemClock.uptimeMillis())) click.run(); });
        return view;
    }

    LinearLayout topBar(CharSequence title, boolean main, Runnable back, Runnable gear, CharSequence backLabel, CharSequence gearLabel) {
        LinearLayout bar = new LinearLayout(context);
        bar.setGravity(Gravity.CENTER_VERTICAL);
        bar.setPadding(dp(main ? 20 : 8), 0, dp(8), 0);
        if (main) {
            UiKit.Icon mark = new UiKit.Icon(context, UiKit.Icon.MARK, palette.ink);
            bar.addView(mark, params(dp(26), dp(26)));
        } else {
            bar.addView(iconButton(UiKit.Icon.BACK, back, backLabel), params(dp(48), dp(48)));
        }
        TextView label = text(title, main ? 18 : 20, palette.ink);
        label.setTypeface(UiKit.display(palette));
        // TalkBack lands here when a screen opens (see MainActivity.render) and can jump between headings.
        label.setAccessibilityHeading(true);
        LinearLayout.LayoutParams labelParams = params(0, WRAP);
        labelParams.weight = 1;
        labelParams.leftMargin = dp(main ? 10 : 4);
        bar.addView(label, labelParams);
        if (gear != null) bar.addView(iconButton(UiKit.Icon.GEAR, gear, gearLabel), params(dp(48), dp(48)));
        bar.setMinimumHeight(dp(56));
        return bar;
    }

    View iconButton(int kind, Runnable click, CharSequence label) {
        FrameLayout frame = new FrameLayout(context);
        UiKit.Icon icon = new UiKit.Icon(context, kind, palette.ink);
        frame.addView(icon, new FrameLayout.LayoutParams(dp(24), dp(24), Gravity.CENTER));
        frame.setContentDescription(label);
        pressable(frame, click);
        return frame;
    }

    LinearLayout row(CharSequence title, CharSequence sub, int subColor, View trailing, Runnable click) {
        LinearLayout row = new LinearLayout(context);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(56));
        row.setPadding(dp(EDGE_DP), dp(10), dp(EDGE_DP), dp(10));
        LinearLayout texts = column();
        TextView head = text(title, 16, palette.ink);
        texts.addView(head);
        if (sub != null && sub.length() > 0) {
            TextView line = text(sub, 13, subColor);
            line.setPadding(0, dp(3), 0, 0);
            texts.addView(line);
        }
        LinearLayout.LayoutParams textParams = params(0, WRAP);
        textParams.weight = 1;
        row.addView(texts, textParams);
        if (trailing != null) {
            // A long button label (a translation, a large font) wraps instead of squeezing the row's own text away.
            if (trailing instanceof TextView) ((TextView) trailing).setMaxWidth(dp(TRAILING_MAX_DP));
            LinearLayout.LayoutParams trailParams = params(WRAP, WRAP);
            trailParams.leftMargin = dp(12);
            row.addView(trailing, trailParams);
        }
        if (click != null) pressable(row, click);
        return row;
    }

    View chevronBox() {
        FrameLayout frame = new FrameLayout(context);
        frame.addView(new UiKit.Icon(context, UiKit.Icon.CHEVRON, palette.sub), new FrameLayout.LayoutParams(dp(20), dp(20), Gravity.CENTER));
        frame.setMinimumWidth(dp(20));
        return frame;
    }

    View iconBox(int kind, int color) {
        FrameLayout frame = new FrameLayout(context);
        frame.addView(new UiKit.Icon(context, kind, color), new FrameLayout.LayoutParams(dp(22), dp(22), Gravity.CENTER));
        return frame;
    }

    View dot(int color) {
        View view = new View(context);
        GradientDrawable shape = new GradientDrawable();
        shape.setShape(GradientDrawable.OVAL);
        shape.setColor(color);
        view.setBackground(shape);
        view.setLayoutParams(params(dp(8), dp(8)));
        return view;
    }

    LinearLayout trailingGroup(View... views) {
        LinearLayout group = new LinearLayout(context);
        group.setGravity(Gravity.CENTER_VERTICAL);
        for (int index = 0; index < views.length; index++) {
            ViewGroup.LayoutParams size = views[index].getLayoutParams();
            int width = size != null && size.width > 0 ? size.width : WRAP;
            int height = size != null && size.height > 0 ? size.height : WRAP;
            LinearLayout.LayoutParams layout = params(width, height);
            if (index > 0) layout.leftMargin = dp(10);
            group.addView(views[index], layout);
        }
        return group;
    }

    /**
     * A row that cannot be used right now: dimmed, and still one item for TalkBack, which then says "disabled" instead of
     * skipping it or reading its texts one by one.
     */
    <T extends View> T disabled(T row) {
        row.setAlpha(0.6f);
        row.setEnabled(false);
        row.setFocusable(true);
        row.setScreenReaderFocusable(true);
        return row;
    }

    LinearLayout radioRow(CharSequence title, CharSequence sub, boolean checked, Runnable click) {
        LinearLayout result = row(title, sub, palette.sub, new UiKit.Radio(context, palette, checked), click);
        result.setAccessibilityDelegate(new View.AccessibilityDelegate() {
            @Override public void onInitializeAccessibilityNodeInfo(View host, android.view.accessibility.AccessibilityNodeInfo info) {
                super.onInitializeAccessibilityNodeInfo(host, info);
                info.setClassName(android.widget.RadioButton.class.getName());
                info.setCheckable(true);
                info.setChecked(checked);
            }
        });
        return result;
    }

    LinearLayout toggleRow(CharSequence title, CharSequence sub, boolean checked, java.util.function.Consumer<Boolean> change) {
        UiKit.Toggle toggle = new UiKit.Toggle(context, palette);
        toggle.setChecked(checked);
        LinearLayout row = row(title, sub, palette.sub, toggle, null);
        row.setMinimumHeight(dp(60));
        row.setPadding(dp(EDGE_DP), dp(6), dp(12), dp(6));
        pressable(row, () -> {
            toggle.performClick();
            change.accept(toggle.isChecked());
        });
        row.setAccessibilityDelegate(new View.AccessibilityDelegate() {
            @Override public void onInitializeAccessibilityNodeInfo(View host, android.view.accessibility.AccessibilityNodeInfo info) {
                super.onInitializeAccessibilityNodeInfo(host, info);
                info.setClassName(android.widget.Switch.class.getName());
                info.setCheckable(true);
                info.setChecked(toggle.isChecked());
            }
        });
        toggle.setClickable(false);
        toggle.setFocusable(false);
        toggle.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        return row;
    }

    TextView section(CharSequence value) {
        TextView view = text(value, 13, palette.sub);
        view.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        view.setPadding(dp(EDGE_DP), dp(20), dp(EDGE_DP), dp(6));
        view.setAccessibilityHeading(true);
        return view;
    }

    Button button(int style, CharSequence label, Runnable click) {
        Button button = UiKit.button(context, palette, style, label);
        button.setOnClickListener(v -> { if (TAPS.accept(android.os.SystemClock.uptimeMillis())) click.run(); });
        return button;
    }

    /**
     * A full-width button. Its height is a minimum, not a fixed size: at a large font scale a long label wraps to a
     * second line and the button grows instead of cutting the text off.
     */
    Button wide(int style, CharSequence label, Runnable click) {
        Button button = button(style, label, click);
        grow(button, style == UiKit.PRIMARY ? 52 : 48);
        button.setLayoutParams(params(MATCH, WRAP, 0, 10));
        return button;
    }

    /**
     * A quiet text button (Skip setup, a browser fallback): underlined, at least the 48dp touch target tall, and wrapping
     * at a large font instead of being cut off.
     */
    Button link(CharSequence label, Runnable click) {
        Button button = button(UiKit.LINK, label, click);
        grow(button, 48);
        return button;
    }

    Button small(CharSequence label, Runnable click) {
        Button button = button(UiKit.TONAL, label, click);
        button.setTextSize(13);
        button.setPadding(dp(12), 0, dp(12), 0);
        button.setMinimumWidth(dp(48));
        grow(button, 48);
        button.setLayoutParams(params(WRAP, WRAP));
        return button;
    }

    /** At least {@code minDp} tall (the touch target), with room above and below a label that wraps. */
    private void grow(Button button, int minDp) {
        button.setMinHeight(dp(minDp));
        button.setMinimumHeight(dp(minDp));
        button.setPadding(button.getPaddingLeft(), dp(8), button.getPaddingRight(), dp(8));
    }

    /**
     * The card a screen opens with (see the game management screen): what this screen is about and its state, followed
     * by the screen's one main button. One padding for every screen, so the cards line up when moving between them.
     */
    UiKit.Band card() {
        UiKit.Band band = new UiKit.Band(context, palette);
        band.setPadding(dp(EDGE_DP), dp(18), dp(EDGE_DP), dp(22));
        return band;
    }

    /** Where a card sits: full width, just under the top bar. */
    LinearLayout.LayoutParams cardParams() {
        return params(MATCH, WRAP, 8, 0);
    }

    /**
     * The block right under a screen's card that holds its one main button (and any quieter second button or the line
     * saying why it waits). One spacing for every screen, so the main button sits at the same place on each.
     */
    LinearLayout actions() {
        LinearLayout box = column();
        box.setPadding(dp(EDGE_DP), dp(16), dp(EDGE_DP), dp(24));
        return box;
    }

    /** A card's title: what the card is about (an account, the server), in the display face and a heading for TalkBack. */
    TextView cardTitle(CharSequence value) {
        TextView view = text(value, 20, palette.ink);
        view.setTypeface(UiKit.display(palette));
        view.setLineSpacing(0, 1.1f);
        view.setAccessibilityHeading(true);
        return view;
    }

    /**
     * A short fact under a card's status line (a server part and its state): a small dot in its tone and the words,
     * lined up with the status text and read by TalkBack as one item.
     */
    LinearLayout addFactLine(LinearLayout parent, int dotColor, CharSequence value) {
        LinearLayout line = new LinearLayout(context);
        line.setGravity(Gravity.TOP);
        LinearLayout.LayoutParams dotParams = params(dp(8), dp(8));
        dotParams.topMargin = dp(6);
        dotParams.rightMargin = dp(10);
        View mark = dot(dotColor);
        mark.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        line.addView(mark, dotParams);
        TextView words = text(value, 14, palette.ink);
        words.setLineSpacing(0, 1.2f);
        LinearLayout.LayoutParams wordsParams = params(0, WRAP);
        wordsParams.weight = 1;
        line.addView(words, wordsParams);
        parent.addView(line, params(MATCH, WRAP, 8, 0));
        return line;
    }

    /** A card's small line saying which game or version it is about. */
    TextView caption(CharSequence value) {
        TextView view = text(value, 13, palette.sub);
        view.setLineSpacing(0, 1.15f);
        return view;
    }

    /**
     * A status line in a card: a coloured dot and what is true now, in medium text that is read out when it changes. The
     * text wraps at a large font size; the dot stays on its first line. Returns the text, for a fix button or a long press.
     */
    TextView addStatusLine(LinearLayout parent, int dotColor, CharSequence title, int titleColor, float top) {
        LinearLayout line = new LinearLayout(context);
        line.setGravity(Gravity.TOP);
        LinearLayout.LayoutParams dotParams = params(dp(10), dp(10));
        dotParams.topMargin = dp(5);
        dotParams.rightMargin = dp(10);
        View mark = dot(dotColor);
        mark.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        line.addView(mark, dotParams);
        TextView status = text(title, 16, titleColor);
        status.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        status.setLineSpacing(0, 1.2f);
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        LinearLayout.LayoutParams statusParams = params(0, WRAP);
        statusParams.weight = 1;
        line.addView(status, statusParams);
        parent.addView(line, params(MATCH, WRAP, top, 0));
        return status;
    }

    /** The lines under a status line, lined up with its text past the dot. */
    LinearLayout statusDetails() {
        LinearLayout details = column();
        details.setPadding(dp(20), 0, 0, 0);
        return details;
    }

    /** A line under a status line: what it means or what to do. */
    TextView statusDetail(LinearLayout details, CharSequence value, int color) {
        TextView view = paragraph(value, color);
        details.addView(view, params(MATCH, WRAP, 6, 0));
        return view;
    }

    TextView paragraph(CharSequence value, int color) {
        TextView view = text(value, 14, color);
        view.setLineSpacing(0, 1.25f);
        return view;
    }
}
