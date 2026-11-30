package com.yyoossk.tabdisplay

import android.content.Context

/**
 * ジェスチャー・ペンのボタン・操作パネルに割り当てられる操作。
 * ID は設定に保存するので変えない。
 */
object Actions {
    /** ジェスチャーの名前（設定の鍵）と、その説明の文字 */
    val gestures = listOf(
        "tap2" to R.string.g_tap2,
        "tap3" to R.string.g_tap3,
        "swipe3u" to R.string.g_swipe3u,
        "swipe3d" to R.string.g_swipe3d,
        "swipe3l" to R.string.g_swipe3l,
        "swipe3r" to R.string.g_swipe3r,
    )

    /** 選べる操作 */
    val ids = listOf(
        "none", "click", "rclick", "mclick", "desktop", "taskview", "alttab", "copy", "paste",
        "undo", "redo", "back", "forward", "keyboard", "menu", "enter", "esc",
    )

    /** ペンのボタン用（Windows のペンの働きのまま、を先頭に足す） */
    val penBtnIds = listOf("barrel") + ids
    val penEraserIds = listOf("eraser") + ids

    fun defaultFor(gesture: String) = when (gesture) {
        "tap2" -> "rclick"
        "tap3" -> "mclick"
        "swipe3u" -> "taskview"
        "swipe3d" -> "desktop"
        "swipe3l" -> "back"
        "swipe3r" -> "forward"
        else -> "none"
    }

    fun label(ctx: Context, id: String): String = ctx.getString(when (id) {
        "none" -> R.string.act_none
        "click" -> R.string.act_click
        "rclick" -> R.string.act_rclick
        "mclick" -> R.string.act_mclick
        "desktop" -> R.string.act_desktop
        "taskview" -> R.string.act_taskview
        "alttab" -> R.string.act_alttab
        "copy" -> R.string.act_copy
        "paste" -> R.string.act_paste
        "undo" -> R.string.act_undo
        "redo" -> R.string.act_redo
        "back" -> R.string.act_back
        "forward" -> R.string.act_forward
        "keyboard" -> R.string.act_keyboard
        "menu" -> R.string.act_menu
        "enter" -> R.string.act_enter
        "esc" -> R.string.act_esc
        "barrel" -> R.string.act_barrel
        "eraser" -> R.string.act_eraser
        else -> R.string.act_none
    })

    /** キーの組み合わせで済む操作（Windows の仮想キー） */
    fun combo(id: String): IntArray? = when (id) {
        "desktop" -> intArrayOf(0x5B, 0x44)      // Win + D
        "taskview" -> intArrayOf(0x5B, 0x09)     // Win + Tab
        "alttab" -> intArrayOf(0x12, 0x09)       // Alt + Tab
        "copy" -> intArrayOf(0x11, 0x43)         // Ctrl + C
        "paste" -> intArrayOf(0x11, 0x56)        // Ctrl + V
        "undo" -> intArrayOf(0x11, 0x5A)         // Ctrl + Z
        "redo" -> intArrayOf(0x11, 0x59)         // Ctrl + Y
        "back" -> intArrayOf(0x12, 0x25)         // Alt + ←
        "forward" -> intArrayOf(0x12, 0x27)      // Alt + →
        "enter" -> intArrayOf(0x0D)
        "esc" -> intArrayOf(0x1B)
        else -> null
    }
}
