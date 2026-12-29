package io.github.dboycht.droidbridge

internal enum class WebcamProfile(
    val id: String, val label: String, val width: Int, val height: Int, val fps: Int,
    private val mbps: Int
) {
    ECONOMY("economy", "省带宽", 1280, 720, 15, 2),
    SMOOTH("smooth", "轻量流畅", 1280, 720, 30, 4),
    BALANCED("balanced", "均衡", 1920, 1080, 30, 8),
    DETAIL("detail", "高清", 1920, 1080, 30, 12);

    fun bitrate(actualWidth: Int, actualHeight: Int): Int {
        val reduced = width == 1920 && maxOf(actualWidth, actualHeight) < width
        return mbps * if (reduced) 500_000 else 1_000_000
    }

    fun header(actualWidth: Int, actualHeight: Int) =
        "H264 $actualWidth $actualHeight $fps\n"

    companion object {
        fun parse(value: String?) = entries.firstOrNull { it.id == value } ?: BALANCED
    }
}
