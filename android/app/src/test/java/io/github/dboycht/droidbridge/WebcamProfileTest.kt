package io.github.dboycht.droidbridge

import org.junit.Assert.assertEquals
import org.junit.Test

class WebcamProfileTest {
    @Test fun previousDesktopAndUnknownOptionsKeepTheOriginalDefaults() {
        for (value in listOf(null, "", "balanced", "future")) {
            val profile = WebcamProfile.parse(value)
            assertEquals(WebcamProfile.BALANCED, profile)
            assertEquals("H264 1920 1080 30\n", profile.header(profile.width, profile.height))
            assertEquals(8_000_000, profile.bitrate(1920, 1080))
        }
    }

    @Test fun lowerBandwidthProfilesShareResolutionButNotRate() {
        val economy = WebcamProfile.parse("economy")
        val smooth = WebcamProfile.parse("smooth")
        assertEquals("H264 1280 720 15\n", economy.header(economy.width, economy.height))
        assertEquals("H264 1280 720 30\n", smooth.header(smooth.width, smooth.height))
        assertEquals(2_000_000, economy.bitrate(1280, 720))
        assertEquals(4_000_000, smooth.bitrate(1280, 720))
    }

    @Test fun negotiatedDimensionsAndBitrateFollowCameraFallback() {
        val detail = WebcamProfile.parse("detail")
        assertEquals("H264 1280 720 30\n", detail.header(1280, 720))
        assertEquals(12_000_000, detail.bitrate(1920, 1080))
        assertEquals(12_000_000, detail.bitrate(1080, 1920))
        assertEquals(6_000_000, detail.bitrate(1280, 720))
        assertEquals(4_000_000, WebcamProfile.BALANCED.bitrate(1280, 720))
    }
}
