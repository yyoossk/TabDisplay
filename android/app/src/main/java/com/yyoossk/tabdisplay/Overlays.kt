package com.yyoossk.tabdisplay

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import java.text.DateFormat
import java.util.Date

/** 大きな矢印（PC の矢印の位置に、タブレット側で大きく描く） */
class CursorView(ctx: Context) : View(ctx) {
    var scale = 3f
    var color = Color.WHITE
    private var px = -1f
    private var py = -1f
    private val fill = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
    private val edge = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; color = Color.BLACK }
    private val path = Path()

    /** x, y は 0〜1（映像の中の位置）。マイナスなら隠す */
    fun moveTo(x: Float, y: Float) {
        px = x; py = y
        invalidate()
    }

    override fun onDraw(c: Canvas) {
        if (px < 0 || py < 0 || width == 0) return
        val d = resources.displayMetrics.density
        val s = 11f * d * scale / 3f * 1.6f
        val x = px * width
        val y = py * height
        // ふつうの矢印の形
        path.reset()
        path.moveTo(x, y)
        path.lineTo(x, y + s * 1.6f)
        path.lineTo(x + s * 0.42f, y + s * 1.2f)
        path.lineTo(x + s * 0.72f, y + s * 1.85f)
        path.lineTo(x + s * 0.95f, y + s * 1.75f)
        path.lineTo(x + s * 0.66f, y + s * 1.1f)
        path.lineTo(x + s * 1.15f, y + s * 1.1f)
        path.close()
        fill.color = color
        edge.strokeWidth = 1.5f * d
        c.drawPath(path, fill)
        c.drawPath(path, edge)
    }
}

/** 画面に書き込み（注釈ペン）。描いた線は PC にも送る */
@SuppressLint("ViewConstructor")
class AnnotView(ctx: Context, private val send: (org.json.JSONObject) -> Unit) : View(ctx) {
    var penColor = Color.parseColor("#FF1744")
    /** 線の太さ（画面の長いほうの辺に対する割合） */
    var penWidth = 0.004f
    private val strokes = ArrayList<Triple<Path, Int, Float>>()
    private var cur: Path? = null
    private val pts = ArrayList<Float>()
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE; strokeCap = Paint.Cap.ROUND; strokeJoin = Paint.Join.ROUND
    }
    /** 映像の位置（root の中）。線の位置を PC の画面の割合に直すのに使う */
    var area = android.graphics.RectF()

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(e: MotionEvent): Boolean {
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                cur = Path().apply { moveTo(e.x, e.y) }
                pts.clear()
                add(e.x, e.y)
            }
            MotionEvent.ACTION_MOVE -> {
                for (i in 0 until e.historySize) { cur?.lineTo(e.getHistoricalX(i), e.getHistoricalY(i)); add(e.getHistoricalX(i), e.getHistoricalY(i)) }
                cur?.lineTo(e.x, e.y)
                add(e.x, e.y)
                // 長い線は途中でも送る（PC 側でも描かれていくように）
                if (pts.size >= 64) flush(true)
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                flush(false)
                cur?.let { strokes.add(Triple(it, penColor, penWidth)) }
                cur = null
            }
        }
        invalidate()
        return true
    }

    private fun add(x: Float, y: Float) {
        if (area.width() <= 0) return
        pts.add(((x - area.left) / area.width()).coerceIn(0f, 1f))
        pts.add(((y - area.top) / area.height()).coerceIn(0f, 1f))
    }

    private fun flush(keepLast: Boolean) {
        if (pts.size < 4) return
        val a = org.json.JSONArray()
        pts.forEach { a.put(it.toDouble()) }
        send(org.json.JSONObject().put("a", "stroke").put("pts", a)
            .put("c", String.format("#%06X", 0xFFFFFF and penColor)).put("w", penWidth.toDouble()))
        if (keepLast) {
            val lx = pts[pts.size - 2]; val ly = pts[pts.size - 1]
            pts.clear(); pts.add(lx); pts.add(ly)
        } else pts.clear()
    }

    fun clear() {
        strokes.clear()
        cur = null
        invalidate()
        send(org.json.JSONObject().put("a", "clear"))
    }

    override fun onDraw(c: Canvas) {
        val long = maxOf(area.width(), area.height(), 1f)
        for ((p, col, w) in strokes) {
            paint.color = col; paint.strokeWidth = maxOf(3f, w * long)
            c.drawPath(p, paint)
        }
        cur?.let { paint.color = penColor; paint.strokeWidth = maxOf(3f, penWidth * long); c.drawPath(it, paint) }
    }
}

/** 置き時計（つないでいないとき） */
class ClockView(ctx: Context) : LinearLayout(ctx) {
    private val time = TextView(ctx).apply {
        setTextColor(Color.WHITE); textSize = 96f; gravity = Gravity.CENTER
        typeface = android.graphics.Typeface.create("sans-serif-thin", android.graphics.Typeface.NORMAL)
    }
    private val date = TextView(ctx).apply { setTextColor(Color.LTGRAY); textSize = 28f; gravity = Gravity.CENTER }
    val note = TextView(ctx).apply { setTextColor(Color.GRAY); textSize = 14f; gravity = Gravity.CENTER }
    private val tick = object : Runnable {
        override fun run() {
            val now = Date()
            time.text = DateFormat.getTimeInstance(DateFormat.SHORT).format(now)
            date.text = DateFormat.getDateInstance(DateFormat.FULL).format(now)
            postDelayed(this, 1000)
        }
    }

    init {
        orientation = VERTICAL
        gravity = Gravity.CENTER
        setBackgroundColor(Color.BLACK)
        addView(time)
        addView(date)
        addView(note)
    }

    override fun onAttachedToWindow() { super.onAttachedToWindow(); post(tick) }
    override fun onDetachedFromWindow() { removeCallbacks(tick); super.onDetachedFromWindow() }
}

/** タッチロック：上にかぶせて全部のタッチを止める。右下の鍵を長押しで外す */
class LockView(ctx: Context, onUnlock: () -> Unit) : FrameLayout(ctx) {
    init {
        isClickable = true
        isFocusable = true
        val key = TextView(ctx).apply {
            text = "🔒"
            textSize = 26f
            setBackgroundColor(Theme.buttonBg)
            val p = (10 * resources.displayMetrics.density).toInt()
            setPadding(p, p, p, p)
            setOnLongClickListener { onUnlock(); true }
            setOnClickListener {
                android.widget.Toast.makeText(ctx, R.string.lock_hint, android.widget.Toast.LENGTH_SHORT).show()
            }
        }
        addView(key, LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT, Gravity.BOTTOM or Gravity.END).apply {
            val m = (12 * resources.displayMetrics.density).toInt()
            setMargins(m, m, m, m)
        })
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent?): Boolean = true
}
