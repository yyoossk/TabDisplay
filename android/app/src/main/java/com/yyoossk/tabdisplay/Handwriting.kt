package com.yyoossk.tabdisplay

import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.os.Handler
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import android.widget.Button
import android.widget.HorizontalScrollView
import android.widget.LinearLayout
import android.widget.TextView
import com.google.mlkit.common.model.DownloadConditions
import com.google.mlkit.common.model.RemoteModelManager
import com.google.mlkit.vision.digitalink.DigitalInkRecognition
import com.google.mlkit.vision.digitalink.DigitalInkRecognitionModel
import com.google.mlkit.vision.digitalink.DigitalInkRecognitionModelIdentifier
import com.google.mlkit.vision.digitalink.DigitalInkRecognizer
import com.google.mlkit.vision.digitalink.DigitalInkRecognizerOptions
import com.google.mlkit.vision.digitalink.Ink
import java.util.Locale

/**
 * 手書きで文字入力。指やペンで書いた字を文字にして、選んだものを PC に送る。
 * 字の見分けは Google の ML Kit（はじめて使うときだけ、その言葉の辞書をダウンロードする。そのあとは通信なしで動く）。
 */
class Handwriting(private val act: Activity, private val onText: (String) -> Unit) {
    private val ui = Handler(Looper.getMainLooper())
    private var recognizer: DigitalInkRecognizer? = null
    private var ink = Ink.builder()
    private var stroke: Ink.Stroke.Builder? = null
    private lateinit var canvas: InkCanvas
    private lateinit var candidates: LinearLayout
    private lateinit var status: TextView
    private val recognize = Runnable { runRecognize() }

    fun show() {
        val d = act.resources.displayMetrics.density
        val col = LinearLayout(act).apply { orientation = LinearLayout.VERTICAL; setPadding((12 * d).toInt(), 0, (12 * d).toInt(), 0) }
        status = TextView(act).apply { setText(R.string.hw_preparing); setTextColor(Color.GRAY) }
        col.addView(status)
        canvas = InkCanvas(act)
        col.addView(canvas, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, (220 * d).toInt()))
        candidates = LinearLayout(act).apply { orientation = LinearLayout.HORIZONTAL }
        col.addView(HorizontalScrollView(act).apply { addView(candidates) })
        val dlg = AlertDialog.Builder(act)
            .setTitle(R.string.hw_title)
            .setView(col)
            .setNeutralButton(R.string.hw_clear, null)
            .setNegativeButton(R.string.hw_close, null)
            .create()
        dlg.setOnShowListener {
            dlg.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener { clear() }
        }
        dlg.setOnDismissListener { try { recognizer?.close() } catch (_: Exception) {} }
        dlg.show()
        prepare()
    }

    private fun prepare() {
        val tags = listOf(Locale.getDefault().toLanguageTag(), Locale.getDefault().language, "en-US")
        var id: DigitalInkRecognitionModelIdentifier? = null
        for (t in tags) {
            id = try { DigitalInkRecognitionModelIdentifier.fromLanguageTag(t) } catch (_: Exception) { null }
            if (id != null) break
        }
        if (id == null) { status.setText(R.string.hw_unsupported); return }
        val model = DigitalInkRecognitionModel.builder(id).build()
        RemoteModelManager.getInstance().download(model, DownloadConditions.Builder().build())
            .addOnSuccessListener {
                recognizer = DigitalInkRecognition.getClient(DigitalInkRecognizerOptions.builder(model).build())
                status.setText(R.string.hw_ready)
            }
            .addOnFailureListener { status.setText(R.string.hw_download_failed) }
    }

    private fun clear() {
        ink = Ink.builder()
        canvas.clear()
        candidates.removeAllViews()
    }

    private fun runRecognize() {
        val r = recognizer ?: return
        r.recognize(ink.build()).addOnSuccessListener { result ->
            candidates.removeAllViews()
            for (c in result.candidates.take(6)) {
                candidates.addView(Button(act).apply {
                    text = c.text
                    isAllCaps = false
                    setOnClickListener {
                        onText(c.text)
                        clear()
                    }
                })
            }
        }
    }

    private inner class InkCanvas(ctx: Context) : View(ctx) {
        private val paths = ArrayList<Path>()
        private var cur: Path? = null
        private val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.WHITE; style = Paint.Style.STROKE; strokeWidth = 5 * ctx.resources.displayMetrics.density
            strokeCap = Paint.Cap.ROUND; strokeJoin = Paint.Join.ROUND
        }

        init { setBackgroundColor(Color.rgb(38, 50, 56)) }

        fun clear() { paths.clear(); cur = null; invalidate() }

        @SuppressLint("ClickableViewAccessibility")
        override fun onTouchEvent(e: MotionEvent): Boolean {
            val t = System.currentTimeMillis()
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    ui.removeCallbacks(recognize)
                    cur = Path().apply { moveTo(e.x, e.y) }
                    stroke = Ink.Stroke.builder().apply { addPoint(Ink.Point.create(e.x, e.y, t)) }
                }
                MotionEvent.ACTION_MOVE -> {
                    cur?.lineTo(e.x, e.y)
                    stroke?.addPoint(Ink.Point.create(e.x, e.y, t))
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    cur?.let { paths.add(it) }
                    cur = null
                    stroke?.let { ink.addStroke(it.build()) }
                    stroke = null
                    // 書き終わって少し待ったら見分ける
                    ui.postDelayed(recognize, 600)
                }
            }
            invalidate()
            return true
        }

        override fun onDraw(c: Canvas) {
            for (p in paths) c.drawPath(p, paint)
            cur?.let { c.drawPath(it, paint) }
        }
    }
}
