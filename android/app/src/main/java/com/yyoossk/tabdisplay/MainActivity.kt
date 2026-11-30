package com.yyoossk.tabdisplay

import android.app.Activity
import android.app.AlertDialog
import android.provider.Settings
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.CheckBox
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.EditText
import android.widget.ScrollView
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import com.google.zxing.integration.android.IntentIntegrator

/**
 * はじめの画面。見た目はあとで差し替える前提で、部品だけ並べている。
 */
class MainActivity : Activity() {

    private lateinit var prefs: Prefs
    private lateinit var recentBox: LinearLayout
    private lateinit var shortcutBox: LinearLayout
    /** 開いてから 1 回だけ自動接続する（切断して戻ってきたときにまたつながらないように） */
    private var autoDone = false
    private val onFound: (Discovery.Found) -> Unit = { f ->
        if (prefs.autoConnect && !autoDone) {
            val t = prefs.recent().firstOrNull { it.pcId == f.id }
            if (t != null) {
                autoDone = true
                runOnUiThread { open(t) }
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = Prefs(this)
        CrashLog.install(this)
        buildUi()
        handleIntent(intent)
        // 初めて開いたときは、準備のしかたを案内する
        val sp = getSharedPreferences("tabdisplay", MODE_PRIVATE)
        if (!sp.getBoolean("guided", false)) {
            sp.edit().putBoolean("guided", true).apply()
            showGuide()
        }
        AppUpdate.check(this, quiet = true)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        refreshRecent()
        Discovery.start(this)
        Discovery.addListener(onFound)
        // PC の「タブレットを呼ぶ」を待つ
        caller = CallListener(this) { pcId ->
            val t = prefs.recent().firstOrNull { it.pcId == pcId } ?: return@CallListener
            runOnUiThread { if (!isFinishing) open(t) }
        }.also { it.start() }
    }

    override fun onPause() {
        Discovery.removeListener(onFound)
        Discovery.stop()
        caller?.stop()
        caller = null
        super.onPause()
    }

    /** QR の URL（tabdisplay://connect?...）や adb からの起動に対応 */
    private fun handleIntent(i: Intent?) {
        val t = Target.fromUri(i?.data) ?: Target.fromAdbIntent(i) ?: return
        open(t)
    }

    private fun open(t: Target) {
        autoDone = true
        startActivity(t.putInto(Intent(this, DisplayActivity::class.java)))
    }

    private fun buildUi() {
        val pad = dp(16)
        val col = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, pad)
        }

        col.addView(title(R.string.usb_title))
        col.addView(body(getString(R.string.usb_body)))

        col.addView(Button(this).apply {
            setText(R.string.guide_open)
            setOnClickListener { showGuide() }
        })

        col.addView(title(R.string.tether_title))
        col.addView(body(getString(R.string.tether_body)))
        col.addView(Button(this).apply {
            setText(R.string.tether_open)
            setOnClickListener { openTetherSettings() }
        })

        col.addView(title(R.string.wifi_title))
        col.addView(body(getString(R.string.wifi_body)))
        col.addView(Button(this).apply {
            setText(R.string.scan_qr)
            setOnClickListener { scan() }
        })

        col.addView(body(getString(R.string.gestures)))
        col.addView(body(getString(R.string.buttons_help)))
        val helpRow = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        helpRow.addView(Button(this).apply {
            setText(R.string.help_menu)
            setOnClickListener { showHelp() }
        })
        helpRow.addView(Button(this).apply {
            setText(R.string.practice_menu)
            setOnClickListener { startActivity(Intent(this@MainActivity, PracticeActivity::class.java)) }
        })
        col.addView(helpRow)

        col.addView(Button(this).apply {
            setText(R.string.sender_open)
            isAllCaps = false
            setOnClickListener { startActivity(Intent(this@MainActivity, SenderActivity::class.java)) }
        })

        col.addView(title(R.string.recent_title))
        recentBox = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        col.addView(recentBox)

        col.addView(title(R.string.settings_title))
        col.addView(CheckBox(this).apply {
            setText(R.string.simple_view)
            isChecked = prefs.simpleView
            setOnCheckedChangeListener { _, b -> prefs.simpleView = b; applySimple() }
        })
        simpleNote = body(getString(R.string.simple_note))
        col.addView(simpleNote)
        advStart = col.childCount
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_stats)
            isChecked = prefs.showStats
            setOnCheckedChangeListener { _, b -> prefs.showStats = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_auto)
            isChecked = prefs.autoConnect
            setOnCheckedChangeListener { _, b -> prefs.autoConnect = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_audio)
            isChecked = prefs.audio
            setOnCheckedChangeListener { _, b -> prefs.audio = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_clip)
            isChecked = prefs.clipboard
            setOnCheckedChangeListener { _, b -> prefs.clipboard = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_split)
            isChecked = prefs.split
            setOnCheckedChangeListener { _, b -> prefs.split = b }
        })
        // 画面の向き
        col.addView(body(getString(R.string.opt_orient)))
        val og = RadioGroup(this).apply { orientation = RadioGroup.HORIZONTAL }
        listOf(0 to R.string.orient_auto, 1 to R.string.orient_land, 2 to R.string.orient_port).forEach { (v, label) ->
            og.addView(RadioButton(this).apply {
                id = View.generateViewId()
                setText(label)
                isChecked = prefs.orientation == v
                setOnCheckedChangeListener { _, b -> if (b) prefs.orientation = v }
            })
        }
        col.addView(og)
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_pip)
            isChecked = prefs.pip
            isEnabled = android.os.Build.VERSION.SDK_INT >= 26
            setOnCheckedChangeListener { _, b -> prefs.pip = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_keymode)
            isChecked = prefs.keyMode
            setOnCheckedChangeListener { _, b -> prefs.keyMode = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_mini)
            isChecked = prefs.mini
            setOnCheckedChangeListener { _, b -> prefs.mini = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_ntouch)
            isChecked = prefs.nativeTouch
            setOnCheckedChangeListener { _, b -> prefs.nativeTouch = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.palm_reject)
            isChecked = prefs.palmReject
            setOnCheckedChangeListener { _, b -> prefs.palmReject = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.power_ask)
            isChecked = prefs.powerAsk
            setOnCheckedChangeListener { _, b -> prefs.powerAsk = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.weak_warn)
            isChecked = prefs.weakWarn
            setOnCheckedChangeListener { _, b -> prefs.weakWarn = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_left)
            isChecked = prefs.leftHanded
            setOnCheckedChangeListener { _, b -> prefs.leftHanded = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_dim)
            isChecked = prefs.dim
            setOnCheckedChangeListener { _, b -> prefs.dim = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_haptic)
            isChecked = prefs.haptic
            setOnCheckedChangeListener { _, b -> prefs.haptic = b }
        })
        // 明るさ・暖色・コントラスト
        fun slider(label: Int, value: Int, max: Int, fmt: (Int) -> String, set: (Int) -> Unit) {
            val t = body("")
            fun show(v: Int) { t.text = getString(label) + "：" + fmt(v) }
            show(value)
            col.addView(t)
            col.addView(SeekBar(this).apply {
                this.max = max
                progress = value
                setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                    override fun onProgressChanged(sb: SeekBar?, p: Int, fromUser: Boolean) { set(p); show(p) }
                    override fun onStartTrackingTouch(sb: SeekBar?) {}
                    override fun onStopTrackingTouch(sb: SeekBar?) {}
                })
            })
        }
        slider(R.string.opt_brightness, maxOf(0, prefs.brightness), 100,
            { if (it < 10) getString(R.string.brightness_system) else "$it%" },
            { prefs.brightness = if (it < 10) -1 else it })
        slider(R.string.opt_warmth, prefs.warmth, 100, { "$it%" }, { prefs.warmth = it })
        slider(R.string.opt_contrast, prefs.contrast - 50, 100, { "${it + 50}%" }, { prefs.contrast = it + 50 })

        // ペン：筆圧のかかり方（0.4〜2.5 倍。まん中が そのまま）
        col.addView(title(R.string.pen_title))
        slider(R.string.opt_pen_curve, ((prefs.penCurve - 0.4f) / 2.1f * 100).toInt().coerceIn(0, 100), 100,
            { p -> val g = 0.4f + p / 100f * 2.1f
                when {
                    g < 0.9f -> getString(R.string.pen_curve_soft)
                    g > 1.1f -> getString(R.string.pen_curve_hard)
                    else -> getString(R.string.pen_curve_normal)
                } },
            { p -> val g = 0.4f + p / 100f * 2.1f; prefs.penCurve = if (g in 0.9f..1.1f) 1f else g })
        fun picker(label: Int, ids: List<String>, get: () -> String, set: (String) -> Unit) {
            col.addView(Button(this).apply {
                fun show() { text = getString(label) + "：" + Actions.label(this@MainActivity, get()) }
                show()
                isAllCaps = false
                setOnClickListener {
                    AlertDialog.Builder(this@MainActivity)
                        .setTitle(label)
                        .setSingleChoiceItems(ids.map { Actions.label(this@MainActivity, it) }.toTypedArray(), ids.indexOf(get())) { d, i ->
                            set(ids[i]); show(); d.dismiss()
                        }.show()
                }
            })
        }
        picker(R.string.pen_btn1, Actions.penBtnIds, { prefs.penBtn1 }, { prefs.penBtn1 = it })
        picker(R.string.pen_btn2, Actions.ids, { prefs.penBtn2 }, { prefs.penBtn2 = it })
        picker(R.string.pen_eraser, Actions.penEraserIds, { prefs.penEraser }, { prefs.penEraser = it })

        // ジェスチャーの割り当て
        col.addView(title(R.string.gestures_title))
        for ((name, label) in Actions.gestures) picker(label, Actions.ids, { prefs.gesture(name) }, { prefs.setGesture(name, it) })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_fling)
            isChecked = prefs.fling
            setOnCheckedChangeListener { _, b -> prefs.fling = b }
        })

        // 見やすさ
        col.addView(title(R.string.view_title))
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_big_cursor)
            isChecked = prefs.bigCursor
            setOnCheckedChangeListener { _, b -> prefs.bigCursor = b }
        })
        slider(R.string.opt_cursor_size, prefs.cursorScale - 2, 4, { "${it + 2}×" }, { prefs.cursorScale = it + 2 })
        col.addView(body(getString(R.string.opt_cvd)))
        val cvdGroup = RadioGroup(this)
        listOf(R.string.cvd_none, R.string.cvd_protan, R.string.cvd_deutan, R.string.cvd_tritan).forEachIndexed { i, label ->
            cvdGroup.addView(RadioButton(this).apply {
                id = View.generateViewId()
                setText(label)
                isChecked = prefs.cvd == i
                setOnCheckedChangeListener { _, b -> if (b) prefs.cvd = i }
            })
        }
        col.addView(cvdGroup)
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_low_latency)
            isChecked = prefs.lowLatency
            setOnCheckedChangeListener { _, b -> prefs.lowLatency = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_keep_last)
            isChecked = prefs.keepLastFrame
            setOnCheckedChangeListener { _, b -> prefs.keepLastFrame = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_clock)
            isChecked = prefs.clockMode
            setOnCheckedChangeListener { _, b -> prefs.clockMode = b }
        })
        col.addView(CheckBox(this).apply {
            setText(R.string.opt_overcharge)
            isChecked = prefs.overchargeWarn
            setOnCheckedChangeListener { _, b -> prefs.overchargeWarn = b }
        })

        col.addView(body(getString(R.string.opt_quality)))
        val group = RadioGroup(this)
        listOf(100 to R.string.quality_full, 75 to R.string.quality_75, 50 to R.string.quality_50).forEach { (q, label) ->
            group.addView(RadioButton(this).apply {
                id = View.generateViewId()
                setText(label)
                isChecked = prefs.quality == q
                setOnCheckedChangeListener { _, b -> if (b) prefs.quality = q }
            })
        }
        col.addView(group)

        col.addView(title(R.string.shortcuts_title))
        col.addView(body(getString(R.string.shortcuts_help)))
        shortcutBox = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        col.addView(shortcutBox)
        refreshShortcuts()

        val tools = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        tools.addView(Button(this).apply {
            setText(R.string.upd_check)
            setOnClickListener { AppUpdate.check(this@MainActivity, quiet = false) }
        })
        val tools2 = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        tools2.addView(Button(this).apply {
            setText(R.string.settings_export)
            setOnClickListener {
                @Suppress("DEPRECATION")
                startActivityForResult(Intent(Intent.ACTION_CREATE_DOCUMENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = "application/json"
                    putExtra(Intent.EXTRA_TITLE, "TabDisplay-tablet-settings.json")
                }, REQ_EXPORT)
            }
        })
        tools2.addView(Button(this).apply {
            setText(R.string.settings_import)
            setOnClickListener {
                @Suppress("DEPRECATION")
                startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = "*/*"
                }, REQ_IMPORT)
            }
        })
        col.addView(tools2)
        tools.addView(Button(this).apply {
            setText(R.string.changelog)
            setOnClickListener { showChangelog() }
        })
        tools.addView(Button(this).apply {
            setText(R.string.log_share)
            setOnClickListener { shareLog() }
        })
        col.addView(tools)

        // 定型文
        col.addView(title(R.string.snippets_title))
        col.addView(body(getString(R.string.snippets_help)))
        col.addView(EditText(this).apply {
            setText(prefs.snippets.joinToString("\n"))
            minLines = 3
            gravity = Gravity.TOP or Gravity.START
            addTextChangedListener(object : android.text.TextWatcher {
                override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                override fun afterTextChanged(e: android.text.Editable?) {
                    prefs.snippets = (e?.toString() ?: "").split('\n')
                }
            })
        })

        advEnd = col.childCount
        settingsCol = col
        applySimple()
        col.addView(title(R.string.notes_title))
        col.addView(body(getString(R.string.notes)).apply { alpha = 0.75f })

        setContentView(ScrollView(this).apply { addView(col) })
    }

    private fun refreshRecent() {
        recentBox.removeAllViews()
        val list = prefs.recent()
        if (list.isEmpty()) {
            recentBox.addView(body(getString(R.string.recent_none)))
            return
        }
        for (t in list) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
            }
            row.addView(Button(this).apply {
                text = t.name
                isAllCaps = false
                setOnClickListener { open(t) }
            }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
            row.addView(Button(this).apply {
                text = "⋯"
                setOnClickListener { targetMenu(t) }
            })
            row.addView(Button(this).apply {
                setText(R.string.forget)
                setOnClickListener { prefs.forget(t); refreshRecent() }
            })
            recentBox.addView(row)
        }
    }

    /** ショートカットのボタンの選び方と並び順 */
    private fun refreshShortcuts() {
        shortcutBox.removeAllViews()
        val order = prefs.shortcutOrder
        val shown = prefs.shortcuts.toSet()
        order.forEachIndexed { i, id ->
            val item = Shortcuts.byId(id) ?: return@forEachIndexed
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
            }
            row.addView(CheckBox(this).apply {
                setText(item.label)
                isChecked = id in shown
                setOnCheckedChangeListener { _, b ->
                    val now = prefs.shortcuts.toMutableSet()
                    if (b) now.add(id) else now.remove(id)
                    prefs.shortcuts = prefs.shortcutOrder.filter { it in now }
                }
            }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
            if (i > 0) row.addView(Button(this).apply {
                text = "↑"
                setOnClickListener {
                    val o = prefs.shortcutOrder.toMutableList()
                    val k = o.indexOf(id)
                    if (k > 0) {
                        o[k] = o[k - 1]
                        o[k - 1] = id
                        prefs.shortcutOrder = o
                        val now = prefs.shortcuts.toSet()
                        prefs.shortcuts = o.filter { it in now }
                        refreshShortcuts()
                    }
                }
            })
            shortcutBox.addView(row)
        }
    }

    /** 更新履歴を見る（アプリに入れてある CHANGELOG.md） */
    private fun showChangelog() {
        val text = try { assets.open("CHANGELOG.md").bufferedReader().readText() } catch (_: Exception) { "" }
        val tv = TextView(this).apply {
            this.text = text
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setTextIsSelectable(true)
            val p = dp(16)
            setPadding(p, p, p, p)
        }
        AlertDialog.Builder(this)
            .setTitle(getString(R.string.changelog) + " — build " + AppUpdate.currentBuild(this))
            .setView(ScrollView(this).apply { addView(tv) })
            .setPositiveButton(R.string.guide_close, null)
            .show()
    }

    /** はじめの案内：USB デバッグのオンのしかた・Wi-Fi・USB テザリング */
    private fun showGuide() {
        AlertDialog.Builder(this)
            .setTitle(R.string.guide_title)
            .setMessage(R.string.guide_body)
            .setPositiveButton(R.string.guide_dev) { _, _ ->
                try { startActivity(Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS)) }
                catch (_: Exception) { startActivity(Intent(Settings.ACTION_DEVICE_INFO_SETTINGS)) }
            }
            .setNeutralButton(R.string.guide_about) { _, _ -> startActivity(Intent(Settings.ACTION_DEVICE_INFO_SETTINGS)) }
            .setNegativeButton(R.string.guide_close, null)
            .setOnDismissListener {
                // 初めてのときは、続けてジェスチャーの練習
                if (!prefs.practiced) startActivity(Intent(this, PracticeActivity::class.java))
            }
            .show()
    }

    private fun openTetherSettings() {
        val i = Intent().setClassName("com.android.settings", "com.android.settings.TetherSettings")
        try { startActivity(i) } catch (_: Exception) {
            try { startActivity(Intent(Settings.ACTION_WIRELESS_SETTINGS)) } catch (_: Exception) {}
        }
    }

    /** 不具合の報告用に、このアプリのログを共有する（メール・メッセージなどに貼れる） */
    private fun shareLog() {
        Thread {
            val text = try {
                val p = Runtime.getRuntime().exec(arrayOf("logcat", "-d", "-v", "time", "-t", "3000"))
                p.inputStream.bufferedReader().readText()
            } catch (e: Exception) { e.toString() }
            val head = "TabDisplay build ${AppUpdate.currentBuild(this)} / Android ${android.os.Build.VERSION.RELEASE} / " +
                "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}\n\n"
            val body = head + text.takeLast(200_000)
            runOnUiThread {
                startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).apply {
                    type = "text/plain"
                    putExtra(Intent.EXTRA_SUBJECT, "TabDisplay log")
                    putExtra(Intent.EXTRA_TEXT, body)
                }, getString(R.string.log_share)))
            }
        }.start()
    }

    private fun scan() {
        IntentIntegrator(this)
            .setDesiredBarcodeFormats(IntentIntegrator.QR_CODE)
            .setPrompt(getString(R.string.scan_prompt))
            .setBeepEnabled(false)
            .setOrientationLocked(false)
            .initiateScan()
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if ((requestCode == REQ_EXPORT || requestCode == REQ_IMPORT)) {
            @Suppress("DEPRECATION")
            super.onActivityResult(requestCode, resultCode, data)
            val uri = data?.data
            if (resultCode != RESULT_OK || uri == null) return
            try {
                if (requestCode == REQ_EXPORT) {
                    contentResolver.openOutputStream(uri)?.use { it.write(SettingsIO.export(this).toByteArray()) }
                    Toast.makeText(this, R.string.settings_exported, Toast.LENGTH_LONG).show()
                } else {
                    val text = contentResolver.openInputStream(uri)?.use { it.bufferedReader().readText() } ?: ""
                    if (SettingsIO.import(this, text)) {
                        Toast.makeText(this, R.string.settings_imported, Toast.LENGTH_LONG).show()
                        recreate()
                    } else {
                        Toast.makeText(this, R.string.settings_import_failed, Toast.LENGTH_LONG).show()
                    }
                }
            } catch (_: Exception) {
                Toast.makeText(this, R.string.settings_import_failed, Toast.LENGTH_LONG).show()
            }
            return
        }
        val r = IntentIntegrator.parseActivityResult(requestCode, resultCode, data)
        if (r == null) {
            @Suppress("DEPRECATION")
            super.onActivityResult(requestCode, resultCode, data)
            return
        }
        val text = r.contents ?: return
        val t = Target.fromUri(try { Uri.parse(text) } catch (_: Exception) { null })
        if (t == null) {
            Toast.makeText(this, R.string.bad_qr, Toast.LENGTH_LONG).show()
            return
        }
        prefs.remember(t)
        open(t)
    }

    private var caller: CallListener? = null
    private var settingsCol: LinearLayout? = null
    private var simpleNote: TextView? = null
    private var advStart = 0
    private var advEnd = 0

    /** かんたん表示：細かい設定を隠す */
    private fun applySimple() {
        val col = settingsCol ?: return
        val hide = prefs.simpleView
        for (i in advStart until minOf(advEnd, col.childCount)) col.getChildAt(i).visibility = if (hide) View.GONE else View.VISIBLE
        simpleNote?.visibility = if (hide) View.VISIBLE else View.GONE
    }

    /** 困ったとき：よくある困りごとと直し方 */
    private fun showHelp() {
        val qs = arrayOf(R.string.help_q1, R.string.help_q2, R.string.help_q3, R.string.help_q4,
            R.string.help_q5, R.string.help_q6, R.string.help_q7, R.string.help_q8)
        val ans = arrayOf(R.string.help_a1, R.string.help_a2, R.string.help_a3, R.string.help_a4,
            R.string.help_a5, R.string.help_a6, R.string.help_a7, R.string.help_a8)
        AlertDialog.Builder(this)
            .setTitle(R.string.help_menu)
            .setItems(qs.map { getString(it) }.toTypedArray()) { _, i ->
                AlertDialog.Builder(this).setTitle(qs[i]).setMessage(ans[i])
                    .setPositiveButton(android.R.string.ok) { _, _ -> showHelp() }
                    .show()
            }
            .setNegativeButton(R.string.guide_close, null)
            .show()
    }

    /** 前につないだ PC のメニュー：ホーム画面に置く・PC を起こす */
    private fun targetMenu(t: Target) {
        AlertDialog.Builder(this)
            .setTitle(t.name)
            .setItems(arrayOf(getString(R.string.home_shortcut), getString(R.string.wake_menu))) { _, i ->
                when (i) {
                    0 -> pinShortcut(t)
                    1 -> {
                        val macs = prefs.macs(t.pcId)
                        if (macs.isEmpty()) Toast.makeText(this, R.string.wake_no_mac, Toast.LENGTH_LONG).show()
                        else {
                            WakeOnLan.send(macs, t.hosts)
                            Toast.makeText(this, R.string.wake_sent, Toast.LENGTH_LONG).show()
                        }
                    }
                }
            }
            .show()
    }

    /** ホーム画面に「この PC につなぐ」アイコンを置く */
    private fun pinShortcut(t: Target) {
        val intent = t.putInto(Intent(this, DisplayActivity::class.java)).setAction(Intent.ACTION_VIEW)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        if (android.os.Build.VERSION.SDK_INT >= 26) {
            val sm = getSystemService(android.content.pm.ShortcutManager::class.java)
            if (sm != null && sm.isRequestPinShortcutSupported) {
                val info = android.content.pm.ShortcutInfo.Builder(this, "pc_" + t.pcId)
                    .setShortLabel(t.name.take(20))
                    .setIcon(android.graphics.drawable.Icon.createWithResource(this, R.mipmap.ic_launcher))
                    .setIntent(intent)
                    .build()
                sm.requestPinShortcut(info, null)
                return
            }
        }
        @Suppress("DEPRECATION")
        val add = Intent("com.android.launcher.action.INSTALL_SHORTCUT")
            .putExtra(Intent.EXTRA_SHORTCUT_INTENT, intent)
            .putExtra(Intent.EXTRA_SHORTCUT_NAME, t.name)
            .putExtra(Intent.EXTRA_SHORTCUT_ICON_RESOURCE, Intent.ShortcutIconResource.fromContext(this, R.mipmap.ic_launcher))
        sendBroadcast(add)
        Toast.makeText(this, R.string.home_shortcut_done, Toast.LENGTH_LONG).show()
    }

    private fun title(res: Int) = TextView(this).apply {
        setText(res)
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 20f)
        setPadding(0, dp(16), 0, dp(4))
    }

    private fun body(s: String) = TextView(this).apply {
        text = s
        setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
    }

    private fun dp(v: Int) = (v * resources.displayMetrics.density + 0.5f).toInt()

    companion object {
        private const val REQ_EXPORT = 21
        private const val REQ_IMPORT = 22
    }
}
