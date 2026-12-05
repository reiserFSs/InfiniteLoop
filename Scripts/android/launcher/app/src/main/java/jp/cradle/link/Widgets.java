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
    static final int MATCH = ViewGroup.LayoutParams.MATCH_PARENT;
    static final int WRAP = ViewGroup.LayoutParams.WRAP_CONTENT;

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
        view.setOnClickListener(v -> click.run());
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
        row.setPadding(dp(20), dp(10), dp(20), dp(10));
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
            LinearLayout.LayoutParams layout = params(WRAP, WRAP);
            if (index > 0) layout.leftMargin = dp(10);
            group.addView(views[index], layout);
        }
        return group;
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
        row.setPadding(dp(20), dp(6), dp(12), dp(6));
        pressable(row, () -> {
            toggle.performClick();
            change.accept(toggle.isChecked());
        });
        toggle.setClickable(false);
        toggle.setFocusable(false);
        return row;
    }

    TextView section(CharSequence value) {
        TextView view = text(value, 13, palette.sub);
        view.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        view.setPadding(dp(20), dp(20), dp(20), dp(6));
        return view;
    }

    Button button(int style, CharSequence label, Runnable click) {
        Button button = UiKit.button(context, palette, style, label);
        button.setOnClickListener(v -> click.run());
        return button;
    }

    Button wide(int style, CharSequence label, Runnable click) {
        Button button = button(style, label, click);
        button.setLayoutParams(params(MATCH, dp(style == UiKit.PRIMARY ? 52 : 48), 0, 10));
        return button;
    }

    Button small(CharSequence label, Runnable click) {
        Button button = button(UiKit.TONAL, label, click);
        button.setTextSize(13);
        button.setPadding(dp(12), 0, dp(12), 0);
        button.setMinimumHeight(dp(36));
        button.setLayoutParams(params(WRAP, dp(36)));
        return button;
    }

    TextView paragraph(CharSequence value, int color) {
        TextView view = text(value, 14, color);
        view.setLineSpacing(0, 1.25f);
        return view;
    }
}
