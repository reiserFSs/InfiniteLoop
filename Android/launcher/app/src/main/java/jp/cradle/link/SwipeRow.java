package jp.cradle.link;

import android.content.Context;
import android.graphics.Typeface;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewConfiguration;
import android.view.accessibility.AccessibilityNodeInfo;
import android.widget.FrameLayout;
import android.widget.TextView;

/**
 * A list row that slides left to show a delete action, like a mail app, and also deletes on a long press.
 * A tap on a slid-open row closes it again; the row's own click works as usual while it is closed.
 */
final class SwipeRow extends FrameLayout {
    private static final int ACTION_DP = 88;
    private static final int DELETE_ACTION = View.generateViewId();

    private final FrameLayout front;
    private final int actionWidth;
    private final int slop;
    private final Runnable onDelete;
    private final Runnable longPress = this::fireLongPress;
    private float downX;
    private float downY;
    private float startTranslation;
    private boolean dragging;
    private boolean pressing;
    private boolean longPressed;
    private boolean open;
    private final Group group;

    /** Keeps at most one row of a list slid open. */
    static final class Group {
        private SwipeRow open;

        void opened(SwipeRow row) {
            if (open != null && open != row) open.close();
            open = row;
        }

        void closed(SwipeRow row) {
            if (open == row) open = null;
        }
    }

    SwipeRow(Context context, Palette palette, Widgets w, View content, CharSequence deleteLabel, Group group, Runnable onDelete) {
        super(context);
        this.group = group;
        this.onDelete = onDelete;
        this.actionWidth = w.dp(ACTION_DP);
        this.slop = ViewConfiguration.get(context).getScaledTouchSlop();
        setClipChildren(true);

        TextView action = w.text(deleteLabel, 15, palette.ground);
        action.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        action.setGravity(Gravity.CENTER);
        action.setBackgroundColor(palette.bad);
        action.setClickable(true);
        action.setOnClickListener(v -> {
            close();
            onDelete.run();
        });
        addView(action, new LayoutParams(actionWidth, LayoutParams.MATCH_PARENT, Gravity.END));

        front = new FrameLayout(context);
        front.setBackgroundColor(palette.ground);
        front.addView(content, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT));
        addView(front, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT));
        action.setVisibility(View.INVISIBLE);

        // Screen readers cannot swipe or long-press, so offer the delete as an action on the row.
        setAccessibilityDelegate(new AccessibilityDelegate() {
            @Override
            public void onInitializeAccessibilityNodeInfo(View host, AccessibilityNodeInfo info) {
                super.onInitializeAccessibilityNodeInfo(host, info);
                info.addAction(new AccessibilityNodeInfo.AccessibilityAction(DELETE_ACTION, deleteLabel));
            }

            @Override
            public boolean performAccessibilityAction(View host, int actionId, android.os.Bundle arguments) {
                if (actionId != DELETE_ACTION) return super.performAccessibilityAction(host, actionId, arguments);
                onDelete.run();
                return true;
            }
        });
    }

    private View action() {
        return getChildAt(0);
    }

    void close() {
        open = false;
        slideTo(0);
        if (group != null) group.closed(this);
    }

    private void slideTo(float translation) {
        front.animate().translationX(translation).setDuration(UiKit.animationsEnabled(getContext()) ? 120 : 0).start();
        if (translation == 0) action().postDelayed(() -> {
            if (front.getTranslationX() == 0) action().setVisibility(View.INVISIBLE);
        }, 140);
    }

    private void fireLongPress() {
        if (!pressing || dragging) return;
        longPressed = true;
        performHapticFeedback(android.view.HapticFeedbackConstants.LONG_PRESS);
        front.setPressed(false);
        close();
        onDelete.run();
    }

    @Override
    public boolean onInterceptTouchEvent(MotionEvent event) {
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_DOWN:
                downX = event.getRawX();
                downY = event.getRawY();
                startTranslation = front.getTranslationX();
                front.animate().cancel();
                dragging = false;
                longPressed = false;
                pressing = true;
                postDelayed(longPress, ViewConfiguration.getLongPressTimeout());
                return false;
            case MotionEvent.ACTION_MOVE: {
                float dx = event.getRawX() - downX;
                float dy = event.getRawY() - downY;
                if (!dragging && Math.abs(dx) > slop && Math.abs(dx) > Math.abs(dy)) {
                    dragging = true;
                    removeCallbacks(longPress);
                    action().setVisibility(View.VISIBLE);
                    if (getParent() != null) getParent().requestDisallowInterceptTouchEvent(true);
                    return true;
                }
                if (Math.abs(dy) > slop) removeCallbacks(longPress);
                return false;
            }
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_CANCEL:
                pressing = false;
                removeCallbacks(longPress);
                // A tap on an open row only closes it; a finished long press must not also click.
                if (event.getActionMasked() == MotionEvent.ACTION_UP && (longPressed || (open && !dragging && event.getX() < getWidth() - actionWidth))) {
                    if (open && !longPressed) close();
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    @Override
    public boolean onTouchEvent(MotionEvent event) {
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_MOVE:
                if (dragging) {
                    float translation = Math.max(-actionWidth, Math.min(0, startTranslation + event.getRawX() - downX));
                    front.setTranslationX(translation);
                }
                return true;
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_CANCEL:
                pressing = false;
                removeCallbacks(longPress);
                if (dragging) {
                    dragging = false;
                    if (front.getTranslationX() < -actionWidth / 2f) {
                        open = true;
                        slideTo(-actionWidth);
                        if (group != null) group.opened(this);
                    } else {
                        close();
                    }
                }
                return true;
            default:
                return true;
        }
    }
}
