package jp.cradle.link;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.ColorFilter;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.StateListDrawable;
import android.animation.ValueAnimator;
import android.os.SystemClock;
import android.provider.Settings;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.accessibility.AccessibilityNodeInfo;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;

final class UiKit {
    static final int STATE_OFF = 0;
    static final int STATE_UP = 1;
    static final int STATE_BOOT = 2;
    static final int STATE_BAD = 3;
    static final int STATE_NOW = 4;

    static final int PRIMARY = 0;
    static final int TONAL = 1;
    static final int OUTLINE = 2;
    static final int LINK = 3;

    private UiKit() { }

    static float density(Context context) {
        return context.getResources().getDisplayMetrics().density;
    }

    static int dp(Context context, float value) {
        return Math.round(value * density(context));
    }

    static Typeface display(Palette palette) {
        return palette.asc ? Typeface.create(Typeface.SERIF, Typeface.BOLD) : Typeface.create("sans-serif-medium", Typeface.NORMAL);
    }

    static boolean animationsEnabled(Context context) {
        try {
            return Settings.Global.getFloat(context.getContentResolver(), Settings.Global.ANIMATOR_DURATION_SCALE, 1f) != 0f;
        } catch (RuntimeException ignored) {
            return true;
        }
    }

    static int stateColor(Palette palette, int state) {
        switch (state) {
            case STATE_UP: return palette.up;
            case STATE_BOOT: return palette.boot;
            case STATE_BAD: return palette.bad;
            case STATE_NOW: return palette.ink;
            default: return palette.off;
        }
    }

    /**
     * A thin outline just inside a slanted bar (the shape Progress and Chain fill): idle markers keep a 3:1 edge against
     * the ground even where their fill is close to it.
     */
    static void outline(Canvas canvas, Paint paint, Path path, float left, float right, float height, float lean,
                        float stroke, int color) {
        float half = stroke / 2;
        float shift = height <= 0 ? 0 : 2 * lean * half / height;
        path.reset();
        path.moveTo(left + lean - shift + half, half);
        path.lineTo(right + lean - shift - half, half);
        path.lineTo(right - lean + shift - half, height - half);
        path.lineTo(left - lean + shift + half, height - half);
        path.close();
        Paint.Style style = paint.getStyle();
        int color0 = paint.getColor();
        float width0 = paint.getStrokeWidth();
        paint.setStyle(Paint.Style.STROKE);
        paint.setStrokeWidth(stroke);
        paint.setColor(color);
        canvas.drawPath(path, paint);
        paint.setStyle(style);
        paint.setColor(color0);
        paint.setStrokeWidth(width0);
    }

    static TextView text(Context context, CharSequence value, float sp, int color) {
        TextView view = new TextView(context);
        view.setText(value);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setTextColor(color);
        view.setIncludeFontPadding(false);
        return view;
    }

    static View divider(Context context, int color) {
        View view = new View(context);
        view.setBackgroundColor(color);
        view.setLayoutParams(new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, Math.max(1, dp(context, 1))));
        return view;
    }

    static Button button(Context context, Palette palette, int style, CharSequence label) {
        Button button = new Button(context);
        button.setAllCaps(false);
        button.setStateListAnimator(null);
        button.setText(label);
        button.setMinHeight(0);
        button.setMinimumHeight(0);
        button.setMinWidth(0);
        button.setMinimumWidth(0);
        button.setIncludeFontPadding(false);
        button.setGravity(Gravity.CENTER);
        float radius = dp(context, palette.asc ? 2 : 6);
        if (style == LINK) {
            button.setBackground(null);
            button.setTextColor(palette.ink);
            button.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
            button.setTypeface(Typeface.DEFAULT_BOLD);
            button.setPaintFlags(button.getPaintFlags() | Paint.UNDERLINE_TEXT_FLAG);
            button.setPadding(dp(context, 12), 0, dp(context, 12), 0);
            return button;
        }
        boolean primary = style == PRIMARY;
        button.setTextSize(TypedValue.COMPLEX_UNIT_SP, primary ? 16 : 15);
        button.setPadding(dp(context, 16), 0, dp(context, 16), 0);
        button.setTypeface(primary ? display(palette) : Typeface.create("sans-serif-medium", Typeface.NORMAL));
        if (primary && palette.asc) button.setLetterSpacing(0.14f);
        StateListDrawable background = new StateListDrawable();
        int textColor = palette.ink;
        if (primary) {
            textColor = palette.onBrand;
            if (palette.asc) {
                background.addState(new int[] {-android.R.attr.state_enabled}, new AscButtonDrawable(palette, context, false, true));
                background.addState(new int[] {android.R.attr.state_pressed}, new AscButtonDrawable(palette, context, true, false));
                background.addState(new int[] {}, new AscButtonDrawable(palette, context, false, false));
            } else {
                background.addState(new int[] {-android.R.attr.state_enabled}, rect(palette.tonal, radius, 0, 0));
                background.addState(new int[] {android.R.attr.state_pressed}, rect(blend(palette.brand, 0xFFFFFFFF, 0.2f), radius, 0, 0));
                background.addState(new int[] {}, rect(palette.brand, radius, 0, 0));
            }
        } else if (style == TONAL) {
            int fill = palette.asc ? Color.TRANSPARENT : palette.tonal;
            int stroke = palette.asc ? palette.frame : 0;
            int width = palette.asc ? dp(context, 1) : 0;
            background.addState(new int[] {-android.R.attr.state_enabled}, rect(Color.TRANSPARENT, radius, palette.rule, dp(context, 1)));
            background.addState(new int[] {android.R.attr.state_pressed}, rect(blend(palette.tonal, palette.ink, 0.12f), radius, stroke, width));
            background.addState(new int[] {}, rect(fill, radius, stroke, width));
        } else {
            int stroke = palette.asc ? palette.frame : palette.sub;
            background.addState(new int[] {-android.R.attr.state_enabled}, rect(Color.TRANSPARENT, radius, palette.rule, dp(context, 1)));
            background.addState(new int[] {android.R.attr.state_pressed}, rect(blend(palette.ground, palette.ink, 0.1f), radius, stroke, dp(context, 1)));
            background.addState(new int[] {}, rect(Color.TRANSPARENT, radius, stroke, dp(context, 1)));
        }
        button.setBackground(background);
        button.setTextColor(new ColorStateList(
            new int[][] {{-android.R.attr.state_enabled}, {}}, new int[] {palette.sub, textColor}));
        return button;
    }

    static GradientDrawable rect(int fill, float radius, int stroke, int strokeWidth) {
        GradientDrawable drawable = new GradientDrawable();
        drawable.setColor(fill);
        drawable.setCornerRadius(radius);
        if (strokeWidth > 0) drawable.setStroke(strokeWidth, stroke);
        return drawable;
    }

    static int blend(int base, int over, float amount) {
        int a = Math.round(Color.alpha(base) * (1 - amount) + Color.alpha(over) * amount);
        int r = Math.round(Color.red(base) * (1 - amount) + Color.red(over) * amount);
        int g = Math.round(Color.green(base) * (1 - amount) + Color.green(over) * amount);
        int b = Math.round(Color.blue(base) * (1 - amount) + Color.blue(over) * amount);
        return Color.argb(a, r, g, b);
    }

    static final class AscButtonDrawable extends Drawable {
        private final Palette palette;
        private final float density;
        private final boolean pressed;
        private final boolean disabled;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);

        AscButtonDrawable(Palette palette, Context context, boolean pressed, boolean disabled) {
            this.palette = palette;
            this.density = density(context);
            this.pressed = pressed;
            this.disabled = disabled;
        }

        @Override
        public void draw(Canvas canvas) {
            Rect bounds = getBounds();
            RectF box = new RectF(bounds);
            paint.setStyle(Paint.Style.FILL);
            if (disabled) {
                paint.setShader(null);
                paint.setColor(palette.tonal);
                canvas.drawRoundRect(box, 2 * density, 2 * density, paint);
                paint.setStyle(Paint.Style.STROKE);
                paint.setStrokeWidth(density);
                paint.setColor(palette.frame);
                RectF edge = new RectF(box);
                edge.inset(density / 2, density / 2);
                canvas.drawRoundRect(edge, 2 * density, 2 * density, paint);
                return;
            }
            paint.setShader(new LinearGradient(0, box.top, 0, box.bottom,
                pressed ? 0xFFC41233 : 0xFFA60E27, pressed ? 0xFF8F0D22 : 0xFF7A0A1C, Shader.TileMode.CLAMP));
            canvas.drawRoundRect(box, 2 * density, 2 * density, paint);
            paint.setShader(null);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(density);
            paint.setColor(0xFFFF4562);
            RectF inner = new RectF(box);
            inner.inset(density / 2, density / 2);
            canvas.drawRoundRect(inner, 2 * density, 2 * density, paint);
            paint.setStyle(Paint.Style.FILL);
            float barTop = box.top + 14 * density;
            float barBottom = box.bottom - 14 * density;
            canvas.drawRect(box.left + 10 * density, barTop, box.left + 13 * density, barBottom, paint);
            canvas.drawRect(box.right - 13 * density, barTop, box.right - 10 * density, barBottom, paint);
        }

        @Override public void setAlpha(int alpha) { paint.setAlpha(alpha); }
        @Override public void setColorFilter(ColorFilter filter) { paint.setColorFilter(filter); }
        @Override public int getOpacity() { return PixelFormat.TRANSLUCENT; }
    }

    static final class HatchDrawable extends Drawable {
        private final Paint fill = new Paint();
        private final Paint line = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final float spacing;
        private final boolean fillBackground;

        HatchDrawable(Context context, int ground, int lineColor, boolean fillBackground) {
            float density = density(context);
            fill.setColor(ground);
            line.setColor(lineColor);
            line.setStrokeWidth(Math.max(1f, density));
            spacing = 5 * density * 1.4142f;
            this.fillBackground = fillBackground;
        }

        @Override
        public void draw(Canvas canvas) {
            Rect bounds = getBounds();
            if (fillBackground) canvas.drawRect(bounds, fill);
            canvas.save();
            canvas.clipRect(bounds);
            for (float offset = -bounds.height(); offset < bounds.width(); offset += spacing) {
                canvas.drawLine(bounds.left + offset, bounds.top, bounds.left + offset + bounds.height(), bounds.bottom, line);
            }
            canvas.restore();
        }

        @Override public void setAlpha(int alpha) { line.setAlpha(alpha); }
        @Override public void setColorFilter(ColorFilter filter) { line.setColorFilter(filter); }
        @Override public int getOpacity() { return PixelFormat.TRANSLUCENT; }
    }

    static final class Band extends LinearLayout {
        private final Palette palette;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();
        private final Drawable hatch;
        private final float cut;

        Band(Context context, Palette palette) {
            super(context);
            this.palette = palette;
            setOrientation(VERTICAL);
            setWillNotDraw(false);
            cut = dp(context, 14);
            hatch = palette.asc ? new HatchDrawable(context, 0, 0x1AD4102F, false) : null;
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float width = getWidth();
            float height = getHeight();
            float density = density(getContext());
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(palette.band);
            if (!palette.asc) {
                path.reset();
                path.moveTo(0, 0);
                path.lineTo(width, 0);
                path.lineTo(width, height - cut);
                path.lineTo(0, height);
                path.close();
                canvas.drawPath(path, paint);
                return;
            }
            canvas.drawRect(0, 0, width, height, paint);
            hatch.setBounds(0, 0, (int) width, (int) height);
            hatch.draw(canvas);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(density);
            paint.setColor(palette.frame);
            canvas.drawRect(density / 2, density / 2, width - density / 2, height - density / 2, paint);
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(palette.line);
            float length = 16 * density;
            float thick = 2 * density;
            canvas.drawRect(0, 0, length, thick, paint);
            canvas.drawRect(0, 0, thick, length, paint);
            canvas.drawRect(width - length, 0, width, thick, paint);
            canvas.drawRect(width - thick, 0, width, length, paint);
            canvas.drawRect(0, height - thick, length, height, paint);
            canvas.drawRect(0, height - length, thick, height, paint);
            canvas.drawRect(width - length, height - thick, width, height, paint);
            canvas.drawRect(width - thick, height - length, width, height, paint);
        }
    }

    static final class Progress extends View {
        private static String lastKey = "";
        private static float lastShown;
        private final Palette palette;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();
        private final float density;
        private final float thickness;
        private float target;
        private float shown;
        private boolean running;
        private String key;

        Progress(Context context, Palette palette, float thicknessDp) {
            super(context);
            this.palette = palette;
            density = density(context);
            thickness = thicknessDp * density;
        }

        void set(String key, float fraction) {
            target = fraction;
            if (!key.equals(this.key)) shown = key.equals(lastKey) ? lastShown : 0f;
            this.key = key;
            lastKey = key;
            invalidate();
            startFrames();
        }

        private void startFrames() {
            if (running || !isAttachedToWindow() || getWindowVisibility() != VISIBLE || !animationsEnabled(getContext())) return;
            running = true;
            postOnAnimation(frame);
        }

        private final Runnable frame = new Runnable() {
            @Override public void run() {
                running = false;
                if (target >= 0) shown += (target - shown) * 0.12f;
                if (target >= 1f && target - shown < 0.005f) shown = target;
                invalidate();
                if (target < 1f || shown < target) startFrames();
            }
        };

        @Override protected void onAttachedToWindow() {
            super.onAttachedToWindow();
            startFrames();
        }

        @Override protected void onDetachedFromWindow() {
            removeCallbacks(frame);
            running = false;
            super.onDetachedFromWindow();
        }

        /** No frames while the launcher is in the background (a server update can run there for minutes). */
        @Override protected void onWindowVisibilityChanged(int visibility) {
            super.onWindowVisibilityChanged(visibility);
            if (visibility == VISIBLE) {
                startFrames();
            } else {
                removeCallbacks(frame);
                running = false;
            }
        }

        @Override
        protected void onMeasure(int widthSpec, int heightSpec) {
            setMeasuredDimension(resolveSize(0, widthSpec), Math.round(thickness));
        }

        private void parallelogram(float left, float right, float lean) {
            path.reset();
            path.moveTo(left + lean, 0);
            path.lineTo(right + lean, 0);
            path.lineTo(right - lean, thickness);
            path.lineTo(left - lean, thickness);
            path.close();
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float lean = thickness * 0.364f / 2;
            float left = lean;
            float right = getWidth() - lean;
            float span = right - left;
            boolean animated = animationsEnabled(getContext());
            long now = SystemClock.uptimeMillis();
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(palette.off);
            parallelogram(left, right, lean);
            canvas.drawPath(path, paint);
            outline(canvas, paint, path, left, right, thickness, lean, density, palette.sub);
            float fillRight;
            if (target < 0) {
                float cycle = animated ? (now % 1400) / 1400f : 0.3f;
                float head = left + span * (cycle * 1.4f);
                float tail = Math.max(left, head - span * 0.35f);
                fillRight = Math.min(right, head);
                if (fillRight <= tail) return;
                canvas.save();
                parallelogram(left, right, lean);
                canvas.clipPath(path);
                paint.setColor(palette.boot);
                parallelogram(tail, fillRight, lean);
                canvas.drawPath(path, paint);
                canvas.restore();
                return;
            }
            float value = animated ? shown : target;
            lastShown = value;
            fillRight = left + span * Math.max(0f, Math.min(1f, value));
            if (fillRight <= left) return;
            canvas.save();
            parallelogram(left, right, lean);
            canvas.clipPath(path);
            paint.setColor(palette.up);
            parallelogram(left, fillRight, lean);
            canvas.drawPath(path, paint);
            if (animated && value < 0.995f) {
                float sweep = (now % 1600) / 1600f;
                float width = Math.max(span * 0.18f, 24 * density);
                float start = left - width + (fillRight - left + width) * sweep;
                paint.setColor(0x66FFFFFF);
                parallelogram(Math.max(left, start), Math.min(fillRight, start + width), lean);
                if (start + width > left && start < fillRight) canvas.drawPath(path, paint);
            }
            canvas.restore();
        }
    }

    static final class Chain extends View {
        private final Palette palette;
        private final Paint segment = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final android.text.TextPaint label = new android.text.TextPaint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();
        private String[] names = new String[0];
        private int[] states = new int[0];
        private float[] fills = new float[0];
        private final float density;
        private boolean ticking;
        private boolean framing;
        private static int lastActive = -1;
        private static float lastShown;
        private int active = -1;
        private float shown;
        /** The labels laid out on up to two lines, for the slot width and line count they were made for. */
        private android.text.StaticLayout[] layouts;
        private float layoutSlot = -1f;
        private int layoutLines;

        Chain(Context context, Palette palette) {
            super(context);
            this.palette = palette;
            density = density(context);
            label.setTextSize(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 12, context.getResources().getDisplayMetrics()));
            label.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        }

        void set(String[] names, int[] states) {
            set(names, states, null);
        }

        void set(String[] names, int[] states, float[] fills) {
            if (!java.util.Arrays.equals(this.names, names)) {
                layouts = null;
                requestLayout();
            }
            this.names = names;
            this.states = states;
            this.fills = fills == null ? new float[states.length] : fills;
            if (fills == null) java.util.Arrays.fill(this.fills, -1f);
            StringBuilder description = new StringBuilder();
            for (int index = 0; index < Math.min(names.length, states.length); index++) {
                if (description.length() > 0) description.append(", ");
                description.append(ProgressSteps.describe(names[index], getContext().getString(ProgressSteps.stateWord(states[index]))));
                if (states[index] == STATE_BOOT && this.fills[index] >= 0) description.append(" ").append(Math.round(this.fills[index] * 100)).append("%");
            }
            setContentDescription(description.toString());
            int previousActive = active;
            active = -1;
            for (int index = 0; index < states.length; index++) {
                if (states[index] == STATE_BOOT && this.fills[index] >= 0) active = index;
            }
            if (active >= 0 && active != previousActive) shown = active == lastActive ? lastShown : 0f;
            lastActive = active;
            invalidate();
            startTick();
            startFrames();
        }

        private void startFrames() {
            if (framing || active < 0 || !isAttachedToWindow() || getWindowVisibility() != VISIBLE
                    || !animationsEnabled(getContext())) return;
            framing = true;
            postOnAnimation(frame);
        }

        private final Runnable frame = new Runnable() {
            @Override public void run() {
                framing = false;
                if (active >= 0) shown += (fills[active] - shown) * 0.12f;
                invalidate();
                startFrames();
            }
        };

        private void startTick() {
            if (ticking || !isAttachedToWindow() || getWindowVisibility() != VISIBLE || !animationsEnabled(getContext())) return;
            for (int index = 0; index < states.length; index++) {
                if (states[index] == STATE_BOOT && fills[index] < 0) {
                    ticking = true;
                    postDelayed(tick, 500);
                    return;
                }
            }
        }

        private final Runnable tick = new Runnable() {
            @Override public void run() {
                ticking = false;
                invalidate();
                startTick();
            }
        };

        @Override protected void onAttachedToWindow() {
            super.onAttachedToWindow();
            startTick();
            startFrames();
        }

        @Override protected void onDetachedFromWindow() {
            removeCallbacks(tick);
            removeCallbacks(frame);
            ticking = false;
            framing = false;
            super.onDetachedFromWindow();
        }

        /** No frames or blink ticks while the launcher is in the background; they start again when it shows. */
        @Override protected void onWindowVisibilityChanged(int visibility) {
            super.onWindowVisibilityChanged(visibility);
            if (visibility == VISIBLE) {
                startTick();
                startFrames();
            } else {
                removeCallbacks(tick);
                removeCallbacks(frame);
                ticking = false;
                framing = false;
            }
        }

        /** The width a label may use: its segment and half the gap to the next one. */
        private float labelSlot(float viewWidth) {
            float gap = 8 * density;
            float lean = 5 * density * 0.364f;
            return ScreenRefresh.slotWidth(viewWidth, names.length, gap, lean) + gap * 0.5f;
        }

        /** One line, or two when a label does not fit (a large font or a long translation): see ScreenRefresh. */
        private int labelLines(float slot) {
            float[] widths = new float[names.length];
            for (int index = 0; index < names.length; index++) widths[index] = label.measureText(names[index]);
            return ScreenRefresh.labelLines(widths, slot, 2);
        }

        @Override
        protected void onMeasure(int widthSpec, int heightSpec) {
            Paint.FontMetrics metrics = label.getFontMetrics();
            int width = resolveSize(0, widthSpec);
            int lines = MeasureSpec.getMode(widthSpec) == MeasureSpec.UNSPECIFIED ? 1 : labelLines(labelSlot(width));
            int height = Math.round(10 * density + 8 * density + lines * (metrics.descent - metrics.ascent));
            setMeasuredDimension(width, height);
        }

        private android.text.StaticLayout labelLayout(int index, float slot, int lines) {
            if (layouts == null || layouts.length != names.length || layoutSlot != slot || layoutLines != lines) {
                layouts = new android.text.StaticLayout[names.length];
                layoutSlot = slot;
                layoutLines = lines;
            }
            if (layouts[index] == null) {
                String name = names[index];
                layouts[index] = android.text.StaticLayout.Builder.obtain(name, 0, name.length(), label, Math.max(1, (int) slot))
                    .setMaxLines(lines)
                    .setEllipsize(android.text.TextUtils.TruncateAt.END)
                    .setIncludePad(false)
                    .build();
            }
            return layouts[index];
        }

        @Override
        protected void onDraw(Canvas canvas) {
            int count = names.length;
            if (count == 0) return;
            float gap = 8 * density;
            float lean = 5 * density * 0.364f;
            float width = (getWidth() - gap * (count - 1) - lean * 2) / count;
            float height = 10 * density;
            boolean on = (SystemClock.uptimeMillis() / 500) % 2 == 0;
            Paint.FontMetrics metrics = label.getFontMetrics();
            float slot = labelSlot(getWidth());
            int lines = labelLines(slot);
            for (int index = 0; index < count; index++) {
                float x = lean + index * (width + gap);
                int state = states[index];
                boolean partial = state == STATE_BOOT && fills[index] >= 0;
                int color = partial ? palette.off : stateColor(palette, state);
                if (state == STATE_BOOT && !partial && animationsEnabled(getContext()) && !on) color = (color & 0x00FFFFFF) | 0x59000000;
                segment.setColor(color);
                path.reset();
                path.moveTo(x + lean, 0);
                path.lineTo(x + width + lean, 0);
                path.lineTo(x + width - lean, height);
                path.lineTo(x - lean, height);
                path.close();
                canvas.drawPath(path, segment);
                if (partial) {
                    boolean animated = animationsEnabled(getContext());
                    float value = Math.max(0f, Math.min(1f, animated && index == active ? shown : fills[index]));
                    if (index == active) lastShown = value;
                    canvas.save();
                    canvas.clipPath(path);
                    segment.setColor(palette.up);
                    canvas.drawRect(x - lean, 0, x - lean + (width + 2 * lean) * value, height, segment);
                    if (animated && value < 0.995f) {
                        float sweepWidth = Math.max(width * 0.25f, 20 * density);
                        float start = x - lean - sweepWidth + (width * value + sweepWidth) * ((SystemClock.uptimeMillis() % 1600) / 1600f);
                        segment.setColor(0x66FFFFFF);
                        float from = Math.max(x - lean, start);
                        float to = Math.min(x - lean + (width + 2 * lean) * value, start + sweepWidth);
                        if (to > from) canvas.drawRect(from, 0, to, height, segment);
                    }
                    canvas.restore();
                }
                // A step not reached yet keeps a 3:1 edge against the band even where its fill is close to it.
                if (state == STATE_OFF || partial) outline(canvas, segment, path, x, x + width, height, lean, density, palette.sub);
                label.setColor(state == STATE_UP || state == STATE_NOW ? palette.ink : palette.sub);
                if (lines > 1) {
                    // A large font or a long translation wraps to a second line (the view measured itself for it).
                    canvas.save();
                    canvas.translate(x - lean, height + 8 * density);
                    labelLayout(index, slot, lines).draw(canvas);
                    canvas.restore();
                    continue;
                }
                // A long translation or a large font must not run into the next step's name: cut it with "…".
                CharSequence name = android.text.TextUtils.ellipsize(names[index], label, Math.max(0f, slot),
                    android.text.TextUtils.TruncateAt.END);
                canvas.drawText(name, 0, name.length(), x - lean, height + 8 * density - metrics.ascent, label);
            }
        }
    }

    static final class Toggle extends View {
        private final Palette palette;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private boolean checked;
        private float progress;
        private ValueAnimator animator;

        Toggle(Context context, Palette palette) {
            super(context);
            this.palette = palette;
            setClickable(true);
            setFocusable(true);
        }

        boolean isChecked() { return checked; }

        void setChecked(boolean value) {
            checked = value;
            progress = value ? 1f : 0f;
            invalidate();
        }

        @Override
        public boolean performClick() {
            checked = !checked;
            if (animator != null) animator.cancel();
            if (animationsEnabled(getContext())) {
                animator = ValueAnimator.ofFloat(progress, checked ? 1f : 0f);
                animator.setDuration(150);
                animator.addUpdateListener(a -> { progress = (float) a.getAnimatedValue(); invalidate(); });
                animator.start();
            } else {
                progress = checked ? 1f : 0f;
                invalidate();
            }
            return super.performClick();
        }

        @Override
        protected void onMeasure(int widthSpec, int heightSpec) {
            setMeasuredDimension(dp(getContext(), 56), dp(getContext(), 48));
        }

        @Override
        public CharSequence getAccessibilityClassName() { return "android.widget.Switch"; }

        @Override
        public void onInitializeAccessibilityNodeInfo(AccessibilityNodeInfo info) {
            super.onInitializeAccessibilityNodeInfo(info);
            info.setCheckable(true);
            info.setChecked(checked);
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float density = density(getContext());
            float trackWidth = 48 * density;
            float trackHeight = 28 * density;
            float left = (getWidth() - trackWidth) / 2;
            float top = (getHeight() - trackHeight) / 2;
            float radius = palette.asc ? 3 * density : trackHeight / 2;
            paint.setColor(blend(palette.off, palette.brand, progress));
            canvas.drawRoundRect(new RectF(left, top, left + trackWidth, top + trackHeight), radius, radius, paint);
            // The off track keeps a 3:1 edge against the ground; it turns into the brand colour as the switch turns on.
            float stroke = density;
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(stroke);
            paint.setColor(blend(palette.sub, palette.brand, progress));
            canvas.drawRoundRect(new RectF(left + stroke / 2, top + stroke / 2, left + trackWidth - stroke / 2,
                top + trackHeight - stroke / 2), radius, radius, paint);
            paint.setStyle(Paint.Style.FILL);
            float knob = 20 * density;
            float travel = trackWidth - knob - 8 * density;
            float knobLeft = left + 4 * density + travel * progress;
            paint.setColor(blend(palette.sub, 0xFFFFFFFF, progress));
            float knobRadius = palette.asc ? 2 * density : knob / 2;
            canvas.drawRoundRect(new RectF(knobLeft, top + 4 * density, knobLeft + knob, top + 4 * density + knob), knobRadius, knobRadius, paint);
        }
    }

    static final class Radio extends View {
        private final Palette palette;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final boolean checked;

        Radio(Context context, Palette palette, boolean checked) {
            super(context);
            this.palette = palette;
            this.checked = checked;
        }

        @Override
        public void onInitializeAccessibilityNodeInfo(android.view.accessibility.AccessibilityNodeInfo info) {
            super.onInitializeAccessibilityNodeInfo(info);
            info.setClassName(android.widget.RadioButton.class.getName());
            info.setCheckable(true);
            info.setChecked(checked);
        }

        @Override
        protected void onMeasure(int widthSpec, int heightSpec) {
            setMeasuredDimension(dp(getContext(), 24), dp(getContext(), 24));
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float density = density(getContext());
            float cx = getWidth() / 2f;
            float cy = getHeight() / 2f;
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(2 * density);
            paint.setColor(checked ? (palette.asc ? 0xFFFF4562 : palette.brand) : palette.sub);
            canvas.drawCircle(cx, cy, 10 * density, paint);
            if (checked) {
                paint.setStyle(Paint.Style.FILL);
                canvas.drawCircle(cx, cy, 5.5f * density, paint);
            }
        }
    }

    static final class Icon extends View {
        static final int GEAR = 0;
        static final int BACK = 1;
        static final int CHEVRON = 2;
        static final int TRAY = 3;
        static final int FOLDER = 4;
        static final int MARK = 5;

        private final int kind;
        private final int color;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();

        Icon(Context context, int kind, int color) {
            super(context);
            this.kind = kind;
            this.color = color;
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float scale = Math.min(getWidth(), getHeight()) / 24f;
            paint.setColor(color);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(1.9f * scale);
            paint.setStrokeCap(Paint.Cap.ROUND);
            paint.setStrokeJoin(Paint.Join.ROUND);
            path.reset();
            switch (kind) {
                case GEAR:
                    canvas.drawCircle(12 * scale, 12 * scale, 3.2f * scale, paint);
                    canvas.drawCircle(12 * scale, 12 * scale, 7 * scale, paint);
                    float[][] ticks = {{12, 2.8f, 12, 5.2f}, {12, 18.8f, 12, 21.2f}, {2.8f, 12, 5.2f, 12}, {18.8f, 12, 21.2f, 12},
                        {5.5f, 5.5f, 7.2f, 7.2f}, {16.8f, 16.8f, 18.5f, 18.5f}, {5.5f, 18.5f, 7.2f, 16.8f}, {16.8f, 7.2f, 18.5f, 5.5f}};
                    for (float[] tick : ticks) canvas.drawLine(tick[0] * scale, tick[1] * scale, tick[2] * scale, tick[3] * scale, paint);
                    break;
                case BACK:
                    path.moveTo(15 * scale, 5 * scale);
                    path.lineTo(8 * scale, 12 * scale);
                    path.lineTo(15 * scale, 19 * scale);
                    canvas.drawPath(path, paint);
                    canvas.drawLine(8.5f * scale, 12 * scale, 20 * scale, 12 * scale, paint);
                    break;
                case CHEVRON:
                    path.moveTo(9 * scale, 6 * scale);
                    path.lineTo(15 * scale, 12 * scale);
                    path.lineTo(9 * scale, 18 * scale);
                    canvas.drawPath(path, paint);
                    break;
                case TRAY:
                    canvas.drawLine(12 * scale, 4 * scale, 12 * scale, 14 * scale, paint);
                    path.moveTo(7.5f * scale, 10 * scale);
                    path.lineTo(12 * scale, 14.5f * scale);
                    path.lineTo(16.5f * scale, 10 * scale);
                    canvas.drawPath(path, paint);
                    canvas.drawLine(5 * scale, 19 * scale, 19 * scale, 19 * scale, paint);
                    break;
                case FOLDER:
                    path.moveTo(3.5f * scale, 7 * scale);
                    path.lineTo(9.5f * scale, 7 * scale);
                    path.lineTo(11.5f * scale, 9.2f * scale);
                    path.lineTo(20.5f * scale, 9.2f * scale);
                    path.lineTo(20.5f * scale, 18 * scale);
                    path.lineTo(3.5f * scale, 18 * scale);
                    path.close();
                    canvas.drawPath(path, paint);
                    break;
                default:
                    paint.setStyle(Paint.Style.FILL);
                    float w = getWidth();
                    float h = getHeight();
                    path.moveTo(map(512, 212, 600, w), map(214, 214, 576, h));
                    path.lineTo(map(812, 212, 600, w), map(790, 214, 576, h));
                    path.lineTo(map(672, 212, 600, w), map(790, 214, 576, h));
                    path.lineTo(map(512, 212, 600, w), map(470, 214, 576, h));
                    path.lineTo(map(352, 212, 600, w), map(790, 214, 576, h));
                    path.lineTo(map(212, 212, 600, w), map(790, 214, 576, h));
                    path.close();
                    canvas.drawPath(path, paint);
                    paint.setColor(0xFFD0183C);
                    path.reset();
                    path.moveTo(map(290, 212, 600, w), map(638, 214, 576, h));
                    path.lineTo(map(445, 212, 600, w), map(588, 214, 576, h));
                    path.lineTo(map(410, 212, 600, w), map(668, 214, 576, h));
                    path.lineTo(map(253, 212, 600, w), map(709, 214, 576, h));
                    path.close();
                    canvas.drawPath(path, paint);
                    break;
            }
        }

        private static float map(float value, float origin, float span, float size) {
            return (value - origin) / span * size;
        }
    }

    static final class Mark extends View {
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();
        private final int state;
        private final Palette palette;

        Mark(Context context, Palette palette, int state) {
            super(context);
            this.palette = palette;
            this.state = state;
        }

        @Override
        protected void onMeasure(int widthSpec, int heightSpec) {
            setMeasuredDimension(dp(getContext(), 22), dp(getContext(), 8));
        }

        @Override
        protected void onDraw(Canvas canvas) {
            float width = getWidth();
            float height = getHeight();
            float lean = height / 2 * 0.364f;
            paint.setColor(stateColor(palette, state));
            path.reset();
            path.moveTo(lean * 2, 0);
            path.lineTo(width, 0);
            path.lineTo(width - lean * 2, height);
            path.lineTo(0, height);
            path.close();
            canvas.drawPath(path, paint);
        }
    }
}
