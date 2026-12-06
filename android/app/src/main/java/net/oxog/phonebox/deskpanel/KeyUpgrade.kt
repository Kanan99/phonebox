package net.oxog.phonebox.deskpanel

import org.json.JSONObject

/**
 * Moving a computer's pairing from the old shared Wi-Fi key to a key of this phone's own, without pairing again. A phone
 * paired before per-phone keys holds the key every phone of that computer shares, so a lost one could not be cut off
 * alone. Over Wi-Fi the app asks the computer once (POST [PATH] with the shared key) and keeps the key that comes back;
 * over USB the pairing refresh does the same on its own. An older agent has no such endpoint and refuses it: the shared
 * key is kept, and the app asks again only a day later (the agent may have been updated by then).
 */
internal object KeyUpgrade {
    const val PATH = "/api/pair/upgrade"
    /** No answer (offline, a timeout): try again after this long. */
    const val AFTER_NO_ANSWER_MS = 10 * 60_000L
    /** The computer said no (an older agent, the shared key no longer accepted): try again after this long. */
    const val AFTER_REFUSAL_MS = 24 * 60 * 60_000L

    private val KEY = Regex("^[A-Za-z0-9_-]{32,128}$")

    /**
     * The last try for one computer: when, and whether the computer answered at all. Kept in the pairing preferences
     * ([encode], [parse]), so "a day later" holds across restarts of the app too, not only while it keeps running.
     */
    class Attempt(val atMs: Long, val answered: Boolean) {
        fun encode(): String = "$atMs:${if (answered) 1 else 0}"

        companion object {
            fun parse(text: String?): Attempt? {
                val parts = text?.split(':') ?: return null
                if (parts.size != 2) return null
                val at = parts[0].toLongOrNull() ?: return null
                return when (parts[1]) { "1" -> Attempt(at, true); "0" -> Attempt(at, false); else -> null }
            }
        }
    }

    /** Whether to ask now: only for a pairing still on the shared key, and not again too soon after the last try. */
    fun due(perPhone: Boolean, last: Attempt?, nowMs: Long): Boolean {
        if (perPhone) return false
        if (last == null) return true
        val wait = if (last.answered) AFTER_REFUSAL_MS else AFTER_NO_ANSWER_MS
        // a clock set back must not hold the next try off for ever
        return nowMs - last.atMs >= wait || nowMs < last.atMs
    }

    sealed class Outcome {
        /** The computer gave this phone a key of its own: store it in place of the shared one. */
        class Upgraded(val token: String) : Outcome()
        /** The computer says this phone already has its own key (409): remember that, ask no more. */
        object AlreadyOwn : Outcome()
        /** Refused or not understood (an older agent): keep the shared key, ask again in a day. */
        object KeepShared : Outcome()
        /** No answer, or a request whose fate is unknown: keep the shared key, ask again soon. */
        object TryLater : Outcome()
    }

    /**
     * What an answer means. [transportUnknown]: the request went out and no answer came back (AgentLink's 504). A 200
     * whose body is not a key of the expected form is treated as a refusal: the shared key keeps working, so nothing is
     * lost by keeping it.
     */
    fun outcome(code: Int?, body: String?, transportUnknown: Boolean = false): Outcome {
        if (code == null || transportUnknown) return Outcome.TryLater
        return when (code) {
            200 -> {
                val j = try { JSONObject(body ?: "") } catch (_: Exception) { null }
                val token = j?.optString("token").orEmpty()
                if (j?.optString("key") == "phone" && KEY.matches(token)) Outcome.Upgraded(token) else Outcome.KeepShared
            }
            409 -> Outcome.AlreadyOwn
            502, 503, 504 -> Outcome.TryLater
            else -> Outcome.KeepShared
        }
    }

    /** Whether a pairing answer (GET /api/pair, POST /api/pair/claim) handed over a key of this phone's own. */
    fun isOwnKey(answer: JSONObject): Boolean = answer.optString("key") == "phone"
}
