package com.molirain.molisync.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

class UpdateCheckerTest {

    private val payload = """
        [
          {"tag_name":"desktop-v0.9.0","html_url":"https://example/desktop"},
          {"tag_name":"server-v0.9.0","html_url":"https://example/server"},
          {"tag_name":"android-v0.5.1","html_url":"https://example/android-051","body":"修复重复下载"},
          {"tag_name":"android-v0.5.2","html_url":"https://example/android-052"},
          {"tag_name":"android-v0.9.9","html_url":"https://example/draft","draft":true},
          {"tag_name":"android-v0.8.0","html_url":"https://example/pre","prerelease":true},
          {"tag_name":"android-vbroken","html_url":"https://example/broken"},
          {"tag_name":"v9.9.9","html_url":"https://example/umbrella"}
        ]
    """.trimIndent()

    @Test
    fun `selects only the android namespace and skips drafts`() {
        val latest = UpdateChecker.selectLatest(payload)

        assertEquals("0.5.2", latest?.version)
        assertEquals("https://example/android-052", latest?.url)
        assertEquals("android-v0.5.2", latest?.tag)
    }

    @Test
    fun `ignores other components even when their version is higher`() {
        val latest = UpdateChecker.selectLatest(payload)
        assertTrue(latest!!.version.startsWith("0.5."))
    }

    @Test
    fun `returns null for an empty or unparsable payload`() {
        assertNull(UpdateChecker.selectLatest("[]"))
        assertNull(UpdateChecker.selectLatest("not json"))
    }

    @Test
    fun `falls back to the releases page when html_url is missing`() {
        val latest = UpdateChecker.selectLatest("""[{"tag_name":"android-v0.5.1"}]""")
        assertEquals(UpdateChecker.RELEASES_PAGE, latest?.url)
    }

    @Test
    fun `compares semantic versions numerically`() {
        assertTrue(UpdateChecker.compareVersions("0.5.2", "0.5.1") > 0)
        assertTrue(UpdateChecker.compareVersions("0.10.0", "0.9.0") > 0)
        assertTrue(UpdateChecker.compareVersions("1.0.0", "0.99.99") > 0)
        assertEquals(0, UpdateChecker.compareVersions("v0.5.1", "0.5.1"))
        assertTrue(UpdateChecker.compareVersions("0.5.0", "0.5.1") < 0)
    }

    @Test
    fun `normalizes prefixes and pre-release suffixes`() {
        assertEquals("0.5.1", UpdateChecker.normalize("v0.5.1"))
        assertEquals("0.5.1", UpdateChecker.normalize("0.5.1-rc1"))
        assertEquals("0.5.1", UpdateChecker.normalize(" 0.5.1+build "))
    }

    @Test
    fun `requires three numeric components`() {
        assertTrue(UpdateChecker.isSemVer("0.5.1"))
        assertFalse(UpdateChecker.isSemVer("0.5"))
        assertFalse(UpdateChecker.isSemVer("0.5.1.2"))
        assertFalse(UpdateChecker.isSemVer("dev"))
    }

    @Test
    fun `extracts apk asset metadata and sha256 digest`() {
        val digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val json = """
            [
              {
                "tag_name": "android-v0.5.5",
                "html_url": "https://github.com/Molirain/Moli_Sync/releases/tag/android-v0.5.5",
                "assets": [
                  {
                    "name": "checksums.txt",
                    "browser_download_url": "https://github.com/Molirain/Moli_Sync/releases/download/android-v0.5.5/checksums.txt",
                    "size": 64
                  },
                  {
                    "name": "insecure.apk",
                    "browser_download_url": "http://github.com/Molirain/Moli_Sync/releases/download/android-v0.5.5/insecure.apk",
                    "size": 100
                  },
                  {
                    "name": "MoliSync-Android-0.5.5.apk",
                    "browser_download_url": "https://github.com/Molirain/Moli_Sync/releases/download/android-v0.5.5/MoliSync-Android-0.5.5.apk",
                    "size": 18245120,
                    "digest": "sha256:${digest.uppercase()}"
                  }
                ]
              }
            ]
        """.trimIndent()

        val latest = UpdateChecker.selectLatest(json)

        assertEquals("0.5.5", latest?.version)
        assertEquals("MoliSync-Android-0.5.5.apk", latest?.assetName)
        assertEquals(18245120L, latest?.assetSize)
        assertEquals(
            "https://github.com/Molirain/Moli_Sync/releases/download/android-v0.5.5/MoliSync-Android-0.5.5.apk",
            latest?.downloadUrl,
        )
        assertEquals(digest, latest?.sha256)
    }

    @Test
    fun `parses and validates sha256 digests`() {
        val hex = "aabbccdd00112233445566778899aabbccddeeff00112233445566778899aabb"
        assertEquals(hex, UpdateChecker.parseSha256Digest("sha256:${hex.uppercase()}"))
        assertEquals(hex, UpdateChecker.parseSha256Digest(hex))
        assertNull(UpdateChecker.parseSha256Digest("sha256:short"))
        assertNull(UpdateChecker.parseSha256Digest("sha256:" + "z".repeat(64)))
        assertNull(UpdateChecker.parseSha256Digest(""))
        assertNull(UpdateChecker.parseSha256Digest(null))
    }

    @Test
    fun `validates apk download url scheme and host`() {
        val valid = AppUpdater.validateDownloadUrl(
            "https://github.com/Molirain/Moli_Sync/releases/download/android-v0.5.5/MoliSync-Android-0.5.5.apk",
        )
        assertTrue(valid.isHttps)
        assertEquals("github.com", valid.host)

        val cdn = AppUpdater.validateDownloadUrl(
            "https://objects.githubusercontent.com/github-production-release-asset/foo.apk",
        )
        assertTrue(cdn.isHttps)

        assertThrows(IOException::class.java) {
            AppUpdater.validateDownloadUrl("http://github.com/Molirain/Moli_Sync/a.apk")
        }
        assertThrows(IOException::class.java) {
            AppUpdater.validateDownloadUrl("https://evil.example.com/MoliSync-Android-0.5.5.apk")
        }
        assertThrows(IOException::class.java) {
            AppUpdater.validateDownloadUrl("not a url")
        }
    }
}
