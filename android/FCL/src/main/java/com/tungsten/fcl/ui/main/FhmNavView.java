package com.tungsten.fcl.ui.main;

import android.content.Context;
import android.content.res.TypedArray;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.util.AttributeSet;
import android.util.TypedValue;
import android.text.TextPaint;
import android.text.TextUtils;
import android.view.accessibility.AccessibilityNodeInfo;

import androidx.annotation.Nullable;
import androidx.core.content.ContextCompat;

import com.tungsten.fcl.R;
import com.tungsten.fcllibrary.component.view.FCLMenuView;
import com.tungsten.fcllibrary.util.ConvertUtils;

/**
 * 繁花梦定制版侧栏导航项（对齐 Win 版 MainWindow.xaml 的 NavBtn 样式）：
 * 高 42dp、圆角 8dp，图标 20dp + 12dp 间距 + 15sp 文字；
 * 选中态背景 #EEF0FB、图标与文字 #5E6AD2，普通态 #4B5563。
 * <p>
 * 继承 FCLMenuView 以复用原有的 setSelected / OnSelectListener 机制，
 * 保证 MainActivity 里 refreshMenuView、playMenuAnim 等逻辑无需改动。
 */
public class FhmNavView extends FCLMenuView {

    private static final int COLOR_TEXT = 0xFF4B5563;
    private static final int COLOR_TEXT_ACTIVE = 0xFF4B56BA;
    private static final int COLOR_SELECTED_BG = 0xFFEEF0FB;

    private final TextPaint labelPaint = new TextPaint(Paint.ANTI_ALIAS_FLAG);
    private final Paint bgPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF bgRect = new RectF();

    private Drawable icon;
    private String label = "";
    private boolean active;

    public FhmNavView(Context context) {
        super(context);
        setup();
    }

    public FhmNavView(Context context, @Nullable AttributeSet attrs) {
        super(context, attrs);
        applyAttrs(attrs);
        setup();
    }

    public FhmNavView(Context context, @Nullable AttributeSet attrs, int defStyleAttr) {
        super(context, attrs, defStyleAttr);
        applyAttrs(attrs);
        setup();
    }

    private void applyAttrs(@Nullable AttributeSet attrs) {
        if (attrs == null) {
            return;
        }
        TypedArray array = getContext().obtainStyledAttributes(attrs, R.styleable.FhmNavView);
        int iconRes = array.getResourceId(R.styleable.FhmNavView_fhmNavIcon, 0);
        String text = array.getString(R.styleable.FhmNavView_fhmNavLabel);
        array.recycle();
        if (iconRes != 0) {
            Drawable d = ContextCompat.getDrawable(getContext(), iconRes);
            icon = d == null ? null : d.mutate();
        }
        if (text != null) {
            label = text;
        }
    }

    private void setup() {
        labelPaint.setTextSize(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 15f, getResources().getDisplayMetrics()));
        labelPaint.setTypeface(Typeface.create(Typeface.DEFAULT, Typeface.NORMAL));
        setPadding(0, 0, 0, 0);
        setBackground(null);
        setFocusable(true);
        setClickable(true);
        setScaleType(ScaleType.FIT_CENTER);
        // 文字是 canvas 画的，读屏和智能体拿不到，这里补上语义
        if (!label.isEmpty()) {
            setContentDescription(label);
        }
    }

    private float dp(float value) {
        return ConvertUtils.dip2px(getContext(), value);
    }

    @Override
    protected void onMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        labelPaint.setTextSize(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 15f, getResources().getDisplayMetrics()));
        int width = MeasureSpec.getMode(widthMeasureSpec) == MeasureSpec.UNSPECIFIED
                ? (int) dp(200f)
                : MeasureSpec.getSize(widthMeasureSpec);
        setMeasuredDimension(width, (int) dp(42f));
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int height = getHeight();
        if (active) {
            bgPaint.setColor(COLOR_SELECTED_BG);
            bgRect.set(0f, 0f, getWidth(), height);
            canvas.drawRoundRect(bgRect, dp(8f), dp(8f), bgPaint);
        }

        int tint = active ? COLOR_TEXT_ACTIVE : COLOR_TEXT;
        float iconSize = dp(20f);
        float iconLeft = dp(10f);
        float iconTop = (height - iconSize) / 2f;
        if (icon != null) {
            icon.setBounds((int) iconLeft, (int) iconTop,
                    (int) (iconLeft + iconSize), (int) (iconTop + iconSize));
            icon.setTint(tint);
            icon.draw(canvas);
        }

        labelPaint.setColor(tint);
        Paint.FontMetrics metrics = labelPaint.getFontMetrics();
        float baseline = height / 2f - (metrics.ascent + metrics.descent) / 2f;
        float textLeft = iconLeft + iconSize + dp(12f);
        CharSequence visible = TextUtils.ellipsize(label, labelPaint, Math.max(0f, getWidth() - textLeft - dp(10f)), TextUtils.TruncateAt.END);
        canvas.drawText(visible.toString(), textLeft, baseline, labelPaint);
        if (isFocused()) {
            bgPaint.setStyle(Paint.Style.STROKE); bgPaint.setStrokeWidth(dp(2f)); bgPaint.setColor(COLOR_TEXT_ACTIVE);
            bgRect.set(dp(1f), dp(1f), getWidth() - dp(1f), getHeight() - dp(1f));
            canvas.drawRoundRect(bgRect, dp(8f), dp(8f), bgPaint); bgPaint.setStyle(Paint.Style.FILL);
        }
    }

    @Override
    public void onInitializeAccessibilityNodeInfo(AccessibilityNodeInfo info) {
        super.onInitializeAccessibilityNodeInfo(info);
        info.setClassName(android.widget.Button.class.getName()); info.setCheckable(true); info.setChecked(active); info.setSelected(active);
    }

    @Override
    public void setSelected(boolean selected) {
        active = selected;
        // 交给 FCLMenuView 维护选中状态并回调 OnSelectListener
        super.setSelected(selected);
        invalidate();
    }
}
