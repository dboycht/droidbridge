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

internal class BridgeUi(private val screen: Activity, private val dark: Boolean = false) {
    private val ivory = Color.rgb(250, 249, 245)
    private val black = Color.rgb(33, 30, 27)
    private val accent = Color.rgb(121, 84, 56)
    private val ink = if (dark) ivory else black
    private val muted = if (dark) Color.rgb(221, 213, 202) else Color.rgb(98, 93, 86)
    // Reapply original sp values, including Android's nonlinear scaling, without
    // recreating the Activity that owns the camera and its USB stream.
    private val fontSizes = java.util.WeakHashMap<TextView, Float>()
    val root: LinearLayout = object : LinearLayout(screen) {
        override fun onConfigurationChanged(newConfig: Configuration) {
            super.onConfigurationChanged(newConfig)
            updateSystemBars(this)
            fontSizes.forEach { (label, sp) -> label.textSize = sp }
            requestLayout()
            ViewCompat.requestApplyInsets(this)
        }
    }.apply {
        orientation = LinearLayout.VERTICAL
        setBackgroundColor(if (dark) black else ivory)
    }

    init {
        WindowCompat.setDecorFitsSystemWindows(screen.window, false)
        // PhoneWindow may not have a DecorView until setContentView installs the root.
        root.doOnAttach { view ->
            updateSystemBars(view)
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

    private fun updateSystemBars(view: View) {
        if (!view.isAttachedToWindow) return
        WindowCompat.getInsetsController(screen.window, view).apply {
            isAppearanceLightStatusBars = !dark
            isAppearanceLightNavigationBars = !dark
        }
    }

    fun dp(value: Int) = (value * screen.resources.displayMetrics.density).roundToInt()

    fun label(size: Float, strong: Boolean = false) = TextView(screen).apply {
        fontSizes[this] = size
        textSize = size
        setTextColor(if (strong) ink else muted)
        if (strong) typeface = Typeface.create(Typeface.SANS_SERIF, 750, false)
        gravity = Gravity.CENTER
        setLineSpacing(dp(3).toFloat(), 1f)
    }

    fun header(section: String, onClick: (() -> Unit)? = null) {
        root.addView(LinearLayout(screen).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(48)
            addView(ImageView(screen).apply {
                setImageResource(R.drawable.ic_link)
                setColorFilter(ink)
            }, dp(26), dp(26))
            addView(label(19f, true).apply {
                text = "DroidBridge"
                gravity = Gravity.START
                setPadding(dp(9), 0, 0, 0)
            }, LinearLayout.LayoutParams(0, -2, 1f))
            addView(label(15f).apply {
                text = section
                setTextColor(accent)
                if (onClick != null) {
                    minHeight = dp(48)
                    minWidth = dp(56)
                    isFocusable = true
                    setOnClickListener { onClick() }
                    background = RippleDrawable(ColorStateList.valueOf(0x22795438), null, null)
                }
            })
        })
        root.addView(View(screen).apply { setBackgroundColor(0xffe5e1da.toInt()) },
            LinearLayout.LayoutParams(-1, dp(1)).apply { topMargin = dp(8) })
    }

    fun body(title: TextView, detail: TextView, symbol: Int) {
        title.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        root.addView(ScrollView(screen).apply {
            isFillViewport = true
            addView(LinearLayout(screen).apply {
                orientation = LinearLayout.VERTICAL
                gravity = Gravity.CENTER
                setPadding(0, dp(20), 0, dp(20))
                addView(ImageView(screen).apply {
                    setImageResource(symbol)
                    setColorFilter(accent)
                }, LinearLayout.LayoutParams(dp(72), dp(72)).apply { bottomMargin = dp(20) })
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
        typeface = Typeface.DEFAULT_BOLD
        val primary = style == ActionStyle.PRIMARY
        val paper = if (dark) black else ivory
        val fg = if (primary) paper else if (style == ActionStyle.STOP) accent else ink
        setTextColor(colors(fg, 0xff625d56.toInt()))
        val ripple = if (fg == ivory) 0x33ffffff else 0x22000000
        background = RippleDrawable(ColorStateList.valueOf(ripple), GradientDrawable().apply {
            cornerRadius = dp(48).toFloat()
            setColor(colors(if (primary) ink else paper, 0xffe5e1da.toInt()))
            if (!primary) setStroke(dp(1), if (dark) muted else 0xffc9c0b5.toInt())
        }, null)
        stateListAnimator = null
    }

    fun bottom(button: Button) {
        root.addView(button, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(10) })
    }
}
