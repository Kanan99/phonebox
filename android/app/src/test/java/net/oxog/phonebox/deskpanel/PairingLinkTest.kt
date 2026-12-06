package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test

/** What a pairing link (QR code, phonebox://pair) may show and change: anyone can make one. */
class PairingLinkTest {
    @Test
    fun anOrdinaryNameIsKept() {
        assertEquals("Desk PC", AgentLink.PairLink.displayName("Desk PC"))
        assertEquals("Ayşe’s MacBook Pro 🍎", AgentLink.PairLink.displayName("Ayşe’s MacBook Pro 🍎"))
        assertEquals("Çalışma Masası", AgentLink.PairLink.displayName("Çalışma Masası"))
    }

    @Test
    fun bidiAndInvisibleCharactersAreDropped() {
        // a right-to-left override turns "Office PC‮gnp.exe" around on screen
        assertEquals("Office PCgnp.exe", AgentLink.PairLink.displayName("Office PC‮gnp.exe"))
        // isolates, embeddings, marks, zero-width characters, the word joiner, a BOM, a soft hyphen and a tag character
        val hidden = "⁦⁧⁨⁩‪‫‬‭‎‏؜​‌‍⁠﻿­󠁁"
        assertEquals("DeskPC", AgentLink.PairLink.displayName("Desk${hidden}PC"))
    }

    @Test
    fun controlCharactersAndLineBreaksAreDropped() {
        assertEquals("Desk PCAddresses: 10.0.0.1",
            AgentLink.PairLink.displayName("Desk PC\n\r\t\u0085  \u0000\u007F\u009BAddresses: 10.0.0.1"))
    }

    @Test
    fun aNameOfNothingVisibleIsYourComputer() {
        assertEquals("your computer", AgentLink.PairLink.displayName(null))
        assertEquals("your computer", AgentLink.PairLink.displayName(""))
        assertEquals("your computer", AgentLink.PairLink.displayName("  ‮​ "))
    }

    @Test
    fun theNameIsAtMost64CharactersWithoutHalfAnEmoji() {
        assertEquals("a".repeat(64), AgentLink.PairLink.displayName("a".repeat(100)))
        // 63 letters and an emoji (two chars) would be 65: the emoji is left out whole, not cut in half
        val name = AgentLink.PairLink.displayName("a".repeat(63) + "🍎" + "b")
        assertEquals("a".repeat(63), name)
        // a lone surrogate (half of an emoji) is not shown either
        assertEquals("ab", AgentLink.PairLink.displayName("a\uD83Cb"))
    }

    private fun pc(id: String) = AgentLink.Pc(id, "PC $id", listOf("192.168.1.2"), 8766, "token-$id")

    @Test
    fun theFirstComputerPairedBecomesActive() {
        val new = pc("b")
        val (list, active) = AgentLink.afterPairing(emptyList(), null, new)
        assertEquals(listOf("b"), list.map { it.id })
        assertEquals("b", active)
    }

    @Test
    fun anotherComputerDoesNotTakeOverTheActiveOne() {
        val (list, active) = AgentLink.afterPairing(listOf(pc("a"), pc("c")), "c", pc("b"))
        assertEquals(listOf("a", "c", "b"), list.map { it.id })
        assertEquals("c", active)
    }

    @Test
    fun withoutAStoredChoiceTheComputerInUseStays() {
        // activePc() uses the first computer when none was picked (or the picked one was forgotten); so does pairing
        assertEquals("a", AgentLink.afterPairing(listOf(pc("a")), null, pc("b")).second)
        assertEquals("a", AgentLink.afterPairing(listOf(pc("a")), "gone", pc("b")).second)
    }

    @Test
    fun pairingTheActiveComputerAgainReplacesItsEntryAndKeepsItActive() {
        val again = pc("a")
        val (list, active) = AgentLink.afterPairing(listOf(pc("a"), pc("c")), "a", again)
        assertEquals(listOf("c", "a"), list.map { it.id })
        assertSame(again, list.last())
        assertEquals("a", active)
    }
}
