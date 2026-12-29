package io.github.dboycht.droidbridge

import android.app.Activity
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.doOnAttach
import kotlin.math.roundToInt

internal enum class ActionStyle { PRIMARY, SECONDARY, STOP }

internal class BridgeUi(private val screen: Activity, dark: Boolean = false) {
    private val accent = Color.rgb(0, 99, 91)
    private val ink = if (dark) Color.WHITE else Color.rgb(19, 39, 47)
    private val muted = if (dark) Color.rgb(206, 221, 225) else Color.rgb(67, 91, 101)
    // Reapply original sp values, including Android's nonlinear scaling, without
    // recreating the Activity that owns the camera and its USB stream.
    private val fontSizes = mutableMapOf<TextView, Float>()
    val root: LinearLayout = object : LinearLayout(screen) {
        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            fontSizes.forEach { (label, sp) -> label.textSize = sp }
            requestLayout()
            ViewCompat.requestApplyInsets(this)
        }
    }.apply {
        orientation = LinearLayout.VERTICAL
        setBackgroundColor(if (dark) Color.rgb(10, 18, 23) else Color.rgb(244, 248, 248))
    }

    init {
        WindowCompat.setDecorFitsSystemWindows(screen.window, false)
        // PhoneWindow may not have a DecorView until setContentView installs the root.
        root.doOnAttach { view ->
            WindowCompat.getInsetsController(screen.window, view).apply {
                isAppearanceLightStatusBars = !dark
                isAppearanceLightNavigationBars = !dark
            }
            ViewCompat.requestApplyInsets(view)
        }
        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            val safe = insets.getInsets(WindowInsetsCompat.Type.systemBars() or
                WindowInsetsCompat.Type.displayCutout())
            val margin = maxOf(dp(20), (view.width - dp(520)) / 2)
            view.setPadding(safe.left + margin, safe.top + dp(12),
                safe.right + margin, safe.bottom + dp(14))
            insets
        }
        root.addOnLayoutChangeListener { v, l, _, r, _, oldL, _, oldR, _ ->
            if (r - l != oldR - oldL) v.requestApplyInsets()
        }
    }

    fun dp(value: Int) = (value * screen.resources.displayMetrics.density).roundToInt()

    fun label(size: Float, strong: Boolean = false) = TextView(screen).apply {
        fontSizes[this] = size
        textSize = size
        setTextColor(if (strong) ink else muted)
        if (strong) typeface = Typeface.DEFAULT_BOLD
        gravity = Gravity.CENTER
        setLineSpacing(dp(3).toFloat(), 1f)
    }

    fun header(section: String) {
        root.addView(LinearLayout(screen).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(ImageView(screen).apply {
                setImageResource(R.drawable.ic_link)
                setColorFilter(ink)
            }, dp(26), dp(26))
            addView(label(19f, true).apply {
                text = "DroidBridge"
                gravity = Gravity.START
                setPadding(dp(9), 0, 0, 0)
            }, LinearLayout.LayoutParams(0, -2, 1f))
            addView(label(14f).apply { text = section })
        })
    }

    fun body(title: TextView, detail: TextView) {
        title.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        root.addView(ScrollView(screen).apply {
            isFillViewport = true
            addView(LinearLayout(screen).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER
                setPadding(0, dp(20), 0, dp(20))
                addView(title)
                addView(detail.apply { setPadding(0, dp(14), 0, 0) })
            })
        }, LinearLayout.LayoutParams(-1, 0, 1f))
    }

    fun action(title: String, style: ActionStyle) = Button(screen).apply {
        fontSizes[this] = 16f
        text = title
        isAllCaps = false
        textSize = 16f
        minHeight = dp(54)
        minWidth = dp(76)
        setPadding(dp(12), dp(10), dp(12), dp(10))
        val enabled = intArrayOf(android.R.attr.state_enabled)
        fun colors(active: Int, inactive: Int) =
            ColorStateList(arrayOf(enabled, intArrayOf()), intArrayOf(active, inactive))
        val fill = when (style) {
            ActionStyle.PRIMARY -> accent
            ActionStyle.SECONDARY -> Color.rgb(220, 237, 235)
            ActionStyle.STOP -> Color.rgb(255, 230, 228)
        }
        val fg = when (style) {
            ActionStyle.PRIMARY -> Color.WHITE
            ActionStyle.SECONDARY -> accent
            ActionStyle.STOP -> Color.rgb(154, 36, 38)
        }
        setTextColor(colors(fg, Color.rgb(63, 86, 92)))
        background = RippleDrawable(ColorStateList.valueOf(0x26000000), GradientDrawable().apply {
            cornerRadius = dp(15).toFloat()
            setColor(colors(fill, Color.rgb(224, 232, 235)))
        }, null)
        stateListAnimator = null
    }

    fun bottom(button: Button) {
        root.addView(button, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(10) })
    }
}
