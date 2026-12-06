package net.oxog.phonebox.deskpanel

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

/** When the app trades the old shared Wi-Fi key for a key of its own, and what it does with each answer. */
class KeyUpgradeTest {
    private val now = 1_800_000_000_000L
    private val key = "A".repeat(43)

    @Test
    fun aPairingOnTheSharedKeyAsksOnceAndAPhoneWithItsOwnKeyNever() {
        assertTrue(KeyUpgrade.due(perPhone = false, last = null, nowMs = now))
        assertFalse(KeyUpgrade.due(perPhone = true, last = null, nowMs = now))
    }

    @Test
    fun afterNoAnswerItAsksAgainSoonAfterARefusalADayLater() {
        val noAnswer = KeyUpgrade.Attempt(now, answered = false)
        assertFalse(KeyUpgrade.due(false, noAnswer, now + KeyUpgrade.AFTER_NO_ANSWER_MS - 1))
        assertTrue(KeyUpgrade.due(false, noAnswer, now + KeyUpgrade.AFTER_NO_ANSWER_MS))
        // an older agent answers 403: the shared key keeps working, and the agent may be updated by tomorrow
        val refused = KeyUpgrade.Attempt(now, answered = true)
        assertFalse(KeyUpgrade.due(false, refused, now + KeyUpgrade.AFTER_NO_ANSWER_MS))
        assertTrue(KeyUpgrade.due(false, refused, now + KeyUpgrade.AFTER_REFUSAL_MS))
        // a clock set back does not hold the next try off for ever
        assertTrue(KeyUpgrade.due(false, refused, now - 1))
    }

    @Test
    fun theLastTryIsKeptAcrossRestarts() {
        val refused = KeyUpgrade.Attempt.parse(KeyUpgrade.Attempt(now, answered = true).encode())!!
        assertEquals(now, refused.atMs)
        assertTrue(refused.answered)
        // read back after a restart, a refusal still holds the next try off for a day
        assertFalse(KeyUpgrade.due(false, refused, now + KeyUpgrade.AFTER_NO_ANSWER_MS))
        assertFalse(KeyUpgrade.Attempt.parse(KeyUpgrade.Attempt(now, answered = false).encode())!!.answered)
        for (bad in listOf(null, "", "x:1", "1:2", "1", "1:1:1")) assertEquals(null, KeyUpgrade.Attempt.parse(bad))
    }

    @Test
    fun aKeyOfItsOwnIsTaken() {
        val outcome = KeyUpgrade.outcome(200, """{"token":"$key","key":"phone"}""")
        assertEquals(key, (outcome as KeyUpgrade.Outcome.Upgraded).token)
    }

    @Test
    fun anOlderAgentOrAnOddAnswerKeepsTheSharedKey() {
        // no such endpoint on an older agent: the Wi-Fi port refuses the path (403), or something else answers 404
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(403, ""))
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(404, "not found"))
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(401, null))
        // a 200 that is not a key of the expected form is never stored in place of a key that works
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(200, "<html>"))
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(200, """{"token":"$key"}"""))
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(200, """{"token":"short","key":"phone"}"""))
        assertSame(KeyUpgrade.Outcome.KeepShared, KeyUpgrade.outcome(200, """{"token":"${key}\n","key":"phone"}"""))
    }

    @Test
    fun aPhoneThatAlreadyHasItsOwnKeyIsTold() {
        assertSame(KeyUpgrade.Outcome.AlreadyOwn, KeyUpgrade.outcome(409, """{"error":"this phone already has a key of its own"}"""))
    }

    @Test
    fun noAnswerIsTriedAgainLater() {
        assertSame(KeyUpgrade.Outcome.TryLater, KeyUpgrade.outcome(null, null))
        // the request went out and nothing came back (AgentLink's 504): a key may have been made, but the next try replaces it
        assertSame(KeyUpgrade.Outcome.TryLater, KeyUpgrade.outcome(504, "", transportUnknown = true))
        assertSame(KeyUpgrade.Outcome.TryLater, KeyUpgrade.outcome(503, """{"error":"offline"}"""))
        assertSame(KeyUpgrade.Outcome.TryLater, KeyUpgrade.outcome(200, """{"token":"$key","key":"phone"}""", transportUnknown = true))
    }

    @Test
    fun aPairingAnswerSaysWhoseKeyItIs() {
        assertTrue(KeyUpgrade.isOwnKey(JSONObject("""{"token":"$key","key":"phone"}""")))
        assertFalse(KeyUpgrade.isOwnKey(JSONObject("""{"token":"$key","key":"shared"}""")))
        // an older agent says nothing: the app then asks to upgrade over Wi-Fi
        assertFalse(KeyUpgrade.isOwnKey(JSONObject("""{"token":"$key"}""")))
    }

    @Test
    fun aStoredPairingKeepsWhetherItsKeyIsItsOwn() {
        val pc = AgentLink.Pc("ab".repeat(32), "Desk PC", listOf("192.168.1.10"), 8766, key, listOf("AA:BB:CC:DD:EE:FF"), perPhone = true)
        val back = AgentLink.Pc.from(pc.json())
        assertTrue(back.perPhone)
        assertEquals(key, back.token)
        assertTrue(back.withMacs(emptyList()).perPhone)
        // a pairing saved by an older version has no flag: it is on the shared key until it is upgraded
        val old = JSONObject(pc.json().toString()).apply { remove("perPhone") }
        assertFalse(AgentLink.Pc.from(old).perPhone)
        val upgraded = AgentLink.Pc.from(old).withKey("B".repeat(43), own = true)
        assertTrue(upgraded.perPhone)
        assertEquals(listOf("AA:BB:CC:DD:EE:FF"), upgraded.macs)
    }
}
