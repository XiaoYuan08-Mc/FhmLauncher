package com.tungsten.fcl.ui.main

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Rect

/**
 * 皮肤贴图 2D 拼图：与 Win 版 SkinService 一致的算法。
 * 头像 = 8×8 脸部 + 帽子层；正面/背面 = 16×32 格 → 64×128 全身半身像。
 */
object SkinPreviewRenderer {

    fun renderHead(skin: Bitmap): Bitmap {
        val out = Bitmap.createBitmap(64, 64, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(out)
        val factor = skin.width / 64f
        drawPart(canvas, skin, 8, 8, 8, 8, 0, 0, 8, factor)
        drawPart(canvas, skin, 40, 8, 8, 8, 0, 0, 8, factor)
        return out
    }

    fun renderBody(skin: Bitmap, front: Boolean): Bitmap {
        val cell = 4
        val out = Bitmap.createBitmap(16 * cell, 32 * cell, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(out)
        val factor = skin.width / 64f
        val modern = skin.width >= 64 && skin.height >= 64

        fun part(sx: Int, sy: Int, dx: Int, dy: Int) =
            drawPart(canvas, skin, sx, sy, 4, 12, dx, dy, cell, factor)

        fun partWide(sx: Int, sy: Int, dx: Int, dy: Int) =
            drawPart(canvas, skin, sx, sy, 8, 12, dx, dy, cell, factor)

        fun partHead(sx: Int, sy: Int) =
            drawPart(canvas, skin, sx, sy, 8, 8, 4, 0, cell, factor)

        if (front) {
            // 手臂在躯干后；64×64 皮肤才有独立左臂和第二层
            part(44, 20, 0, 8)
            part(if (modern) 36 else 44, if (modern) 52 else 20, 12, 8)
            if (modern) {
                part(44, 36, 0, 8)
                part(52, 52, 12, 8)
            }

            partWide(20, 20, 4, 8)
            if (modern) partWide(20, 36, 4, 8)

            part(4, 20, 4, 20)
            part(if (modern) 20 else 4, if (modern) 52 else 20, 8, 20)
            if (modern) {
                part(4, 36, 4, 20)
                part(4, 52, 8, 20)
            }

            partHead(8, 8)
            partHead(40, 8)
        } else {
            part(48, 20, 0, 8)
            part(if (modern) 40 else 48, if (modern) 52 else 20, 12, 8)
            if (modern) {
                part(48, 36, 0, 8)
                part(56, 52, 12, 8)
            }

            partWide(32, 20, 4, 8)
            if (modern) partWide(32, 36, 4, 8)

            part(8, 20, 4, 20)
            part(if (modern) 24 else 8, if (modern) 52 else 20, 8, 20)
            if (modern) {
                part(8, 36, 4, 20)
                part(8, 52, 8, 20)
            }

            partHead(24, 8)
            partHead(56, 8)
        }
        return out
    }

    private fun drawPart(
        canvas: Canvas,
        skin: Bitmap,
        sx: Int,
        sy: Int,
        sw: Int,
        sh: Int,
        dx: Int,
        dy: Int,
        cell: Int,
        factor: Float
    ) {
        val src = Rect(
            (sx * factor).toInt(),
            (sy * factor).toInt(),
            ((sx + sw) * factor).toInt(),
            ((sy + sh) * factor).toInt()
        )
        val dst = Rect(
            dx * cell,
            dy * cell,
            (dx + sw) * cell,
            (dy + sh) * cell
        )
        val paint = Paint().apply {
            isAntiAlias = false
            isFilterBitmap = false
            isDither = false
        }
        canvas.drawBitmap(skin, src, dst, paint)
    }
}
