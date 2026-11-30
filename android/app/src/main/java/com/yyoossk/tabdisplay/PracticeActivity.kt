package com.yyoossk.tabdisplay

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Color
import android.os.Bundle
import android.os.SystemClock
import android.view.Gravity
import android.view.MotionEvent
import android.widget.Button
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import kotlin.math.abs
import kotlin.math.hypot

/**
 * ジェスチャーの練習。タップ・長押し・1 本指でスクロール・2 本指でタップ・2 本指で広げる を、実際にやってみる。
 * できたら次に進む。
 */
class PracticeActivity : Activity() {
    private val steps = listOf(
        R.string.pr_tap, R.string.pr_long, R.string.pr_drag, R.string.pr_tap2, R.string.pr_pinch,
    )
    private var step = 0
    private lateinit var title: TextView
    private lateinit var hint: TextView
    private lateinit var pad: TextView

    // 判定用
    private var downAt = 0L
    private var downX = 0f
    private var downY = 0f
    private var maxPointers = 0
    private var moved = 0f
    private var startDist = 0f
    private var pinchDone = false
    private var longDone = false
    private val longCheck = Runnable { if (step == 1 && moved < slop()) { longDone = true; ok() } }

    @SuppressLint("ClickableViewAccessibility")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val d = resources.displayMetrics.density
        val col = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.rgb(16, 20, 24))
            setPadding((24 * d).toInt(), (24 * d).toInt(), (24 * d).toInt(), (24 * d).toInt())
        }
        title = TextView(this).apply { setTextColor(Color.WHITE); textSize = 24f }
        hint = TextView(this).apply { setTextColor(Color.LTGRAY); textSize = 16f; setText(R.string.pr_help) }
        pad = TextView(this).apply {
            setTextColor(Color.WHITE); textSize = 20f; gravity = Gravity.CENTER
            setBackgroundColor(Color.rgb(38, 50, 56))
        }
        col.addView(title)
        col.addView(hint)
        col.addView(pad, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f).apply { topMargin = (16 * d).toInt() })
        col.addView(Button(this).apply {
            setText(R.string.pr_skip)
            setOnClickListener { finishPractice() }
        })
        setContentView(FrameLayout(this).apply { addView(col) })
        pad.setOnTouchListener { _, e -> onPad(e); true }
        showStep()
    }

    private fun slop() = 24 * resources.displayMetrics.density

    private fun showStep() {
        if (step >= steps.size) {
            title.setText(R.string.pr_done)
            pad.setText(R.string.pr_done_body)
            pad.setOnTouchListener(null)
            pad.setOnClickListener { finishPractice() }
            return
        }
        title.text = getString(R.string.pr_step, step + 1, steps.size)
        pad.setText(steps[step])
        pad.setBackgroundColor(Color.rgb(38, 50, 56))
    }

    private fun ok() {
        pad.removeCallbacks(longCheck)
        pad.setBackgroundColor(Color.rgb(46, 125, 50))
        pad.setText(R.string.pr_ok)
        step++
        pad.postDelayed({ showStep() }, 900)
    }

    private fun onPad(e: MotionEvent) {
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downAt = SystemClock.elapsedRealtime(); downX = e.x; downY = e.y
                maxPointers = 1; moved = 0f; pinchDone = false; longDone = false
                if (step == 1) pad.postDelayed(longCheck, 600)
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                maxPointers = maxOf(maxPointers, e.pointerCount)
                pad.removeCallbacks(longCheck)
                if (e.pointerCount == 2) startDist = hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1))
            }
            MotionEvent.ACTION_MOVE -> {
                moved = maxOf(moved, hypot(e.x - downX, e.y - downY))
                if (moved > slop()) pad.removeCallbacks(longCheck)
                if (step == 2 && maxPointers == 1 && moved > 120 * resources.displayMetrics.density) ok()
                if (step == 4 && e.pointerCount >= 2 && !pinchDone) {
                    val dist = hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1))
                    if (abs(dist - startDist) > 80 * resources.displayMetrics.density) { pinchDone = true; ok() }
                }
            }
            MotionEvent.ACTION_UP -> {
                pad.removeCallbacks(longCheck)
                val t = SystemClock.elapsedRealtime() - downAt
                if (step == 0 && maxPointers == 1 && t < 400 && moved < slop()) ok()
                else if (step == 3 && maxPointers == 2 && t < 500 && moved < slop() * 2) ok()
            }
        }
    }

    private fun finishPractice() {
        Prefs(this).practiced = true
        finish()
    }
}
