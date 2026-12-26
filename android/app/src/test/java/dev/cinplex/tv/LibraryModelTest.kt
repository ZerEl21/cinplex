package dev.cinplex.tv

import androidx.compose.ui.graphics.Color
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LibraryModelTest {
    private val first = SeasonInfo(2, null, 2022, "s2", 5)
    private val second = first.copy(number = 4, poster = "s4")
    private val show = Destination.Show(7)
    private val title = CatalogTitle(7, "Сериал", null, 2020, null, 5, 1, 5)
    private val series = Series(Card(title, null, null), listOf(first), emptyList())

    @Test
    fun upperSectionCrossesTheScreenEdgeIntactInBothDirections() {
        assertEquals(66f, ShelfMotion.titleY(0f), 0f)
        assertEquals(231f, ShelfMotion.headingY(0f), 0f)
        assertEquals(470f, ShelfMotion.headingY(1f), 0f)
        // От названия ряда до нижнего края увеличенной афиши.
        val bottom = 26f + 10f + 183f * (1f + .065f / 2)
        assertTrue(ShelfMotion.headingY(-1f) + bottom < 0f)
        for (frame in 0..100) {
            val distance = -frame / 100f
            assertEquals(1f, ShelfMotion.titleAlpha(distance), 0f)
            assertEquals(165f, ShelfMotion.headingY(distance) - ShelfMotion.titleY(distance), .001f)
        }
    }

    @Test
    fun lowerTitleOnlyAppearsInTheFreeSpaceBetweenPostersAndHeading() {
        assertEquals(0f, ShelfMotion.titleAlpha(1f), 0f)
        assertTrue(ShelfMotion.titleAlpha(.25f) in 0.01f..0.99f)
        var previous = 0f
        for (frame in 0..100) {
            val lower = 1f - frame / 100f
            val alpha = ShelfMotion.titleAlpha(lower)
            assertTrue(alpha >= previous && alpha <= 1f)
            previous = alpha
            if (alpha == 0f) continue
            val top = ShelfMotion.titleY(lower)
            assertTrue(top > ShelfMotion.headingY(lower - 1f) + 225f)
            assertTrue(top + 124f < ShelfMotion.headingY(lower))
        }
    }

    @Test
    fun rapidKeysBeforeRedrawSelectLatestTargetAndKeepOtherRowPosition() {
        val films = (1L..4L).map { Tile(Destination.Film(it, null), "Фильм $it") }
        val rows = listOf(
            HomeRow(Shelf.FILMS, CatalogPage(films, false)),
            HomeRow(Shelf.SHOWS, CatalogPage(listOf(Tile(show, "Сериал")), false))
        )
        val position = HomePosition()
        repeat(3) { position.move(rows, 1, 0) }
        assertEquals(films.last().target, position.select(rows))
        position.move(rows, 0, 1)
        assertEquals(show, position.select(rows))
        position.move(rows, 0, -1)
        position.move(rows, -1, 0)
        assertEquals(films[2].target, position.select(rows))
    }

    @Test
    fun backFromEitherMenuTileReturnsToTheSelectionInTheFirstVisibleRow() {
        val rows = listOf(
            HomeRow(
                Shelf.CONTINUE,
                CatalogPage(listOf(Tile(Destination.File(1), "Видео"), Tile(Destination.File(3), "Другое")), false)
            ),
            HomeRow(Shelf.FILMS, CatalogPage(listOf(Tile(Destination.Film(2, null), "Фильм")), false)),
            HomeRow(Shelf.SHOWS, CatalogPage(listOf(Tile(show, "Сериал")), false)),
            HomeRow(
                Shelf.MENU,
                CatalogPage(listOf(Tile(Destination.Videos, "Каталог"), Tile(Destination.Settings, "Настройки")), false)
            )
        )
        for (start in 0 until rows.lastIndex) {
            val visible = rows.drop(start)
            for (menuIndex in 0..1) {
                val position = HomePosition().apply { this.rows = visible }
                position.move(visible, 1, 0)
                position.move(visible, 0, visible.lastIndex)
                position.move(visible, menuIndex, 0)
                assertTrue(position.backFromMenu())
                assertEquals(visible.first().items.last().target, position.select(visible))
                assertFalse(position.backFromMenu())
                position.move(visible, 0, visible.lastIndex)
                assertEquals(rows.last().items[menuIndex].target, position.select(visible))
            }
        }
        val menuOnly = HomePosition().apply {
            this.rows = rows.takeLast(1)
            shelf = Shelf.MENU
        }
        assertFalse(menuOnly.backFromMenu())
    }

    @Test
    fun singleSeasonNeverShowsSeriesPosterWhileWaitingForSeason() {
        val tile = Tile(show, "Сериал", "series", seasons = 1)
        assertNull(tile.coverUrl(null))
        assertEquals("s2", tile.coverUrl(PreviewInfo(season = first)))
        assertEquals("series", tile.coverUrl(PreviewInfo(season = first.copy(poster = null))))
        assertEquals("series", tile.coverUrl(PreviewInfo()))
        assertEquals("series", tile.copy(seasons = 2).coverUrl(null))
    }

    @Test
    fun continueUsesPosterAlreadyChosenByServer() {
        val tile = Tile(show.copy(season = 2), "Сериал", "s2")
        assertEquals("s2", tile.coverUrl(null))
        assertEquals("s2", tile.coverUrl(PreviewInfo()))
    }

    @Test
    fun focusWaitsForMetadataAndKeepsSamePhotoAcrossPagesAndSeasons() {
        val header = HeaderInfo("Сериал", listOf("2022"), photo = "scene", poster = "s2", shelf = Shelf.SHOWS)
        assertNull(header.copy(pending = true).background)
        assertEquals(BackgroundKey("scene", null), header.background)
        assertEquals(header.background, header.copy(episode = "Серия 1", shelf = null, poster = "s4").background)
        assertEquals(BackgroundKey(null, "s2"), header.copy(photo = null).background)
        assertEquals(BackgroundKey(null, "s4"), header.copy(photo = null, poster = "s4").background)
    }

    @Test
    fun accentRequiresDistinctAndSufficientlyFrequentHue() {
        val bins = FloatArray(24)
        bins[0] = 100f
        bins[23] = 80f // красные по разные стороны 0°
        bins[2] = 60f
        bins[12] = 7f
        assertNull(artworkTones(bins, 1000).accent)
        bins[12] = 20f
        assertEquals(Color.hsv(180f, .70f, .54f), artworkTones(bins, 1000).accent)
    }

    @Test
    fun transparentAndNearlyGrayImagesUseNeutralColor() {
        val bins = FloatArray(24)
        val empty = artworkTones(bins, 0)
        bins[8] = 1f
        assertEquals(empty, artworkTones(bins, 1000))
        assertNull(empty.accent)
    }

    @Test
    fun onlyLocalSeasonSkipsSeriesButContinueCanTargetOneOfMany() {
        assertEquals(first, series.visibleSeason(show))
        val many = series.copy(seasons = listOf(first, second))
        assertNull(many.visibleSeason(show))
        assertEquals(second, many.visibleSeason(show.copy(season = 4)))
        assertNull(series.visibleSeason(show.copy(season = 4)))
    }

    @Test
    fun enterAtServerSuggestionThenKeepSelectedEpisodeWhenProgressChanges() {
        val episodes = listOf(2L, 6L, 9L).map { Episode(it, emptyList(), null, null, emptyList()) }
        val season = Season(first, 6L, episodes)
        assertEquals(1, season.focusIndex(null))
        assertEquals(0, season.focusIndex(2L))
        assertEquals(1, season.focusIndex(88L))
        assertEquals(2, season.copy(focusEpisodeId = 2L).focusIndex(9L))
    }

    @Test
    fun reorderingAndRemovalOfResumeEntries() {
        val chosen = Tile(show.copy(season = 4), "Сериал")
        val film = Tile(Destination.Film(7, 9), "Фильм")
        val earlier = Tile(show.copy(season = 2), "Сериал")
        assertEquals(2, listOf(film, earlier, chosen).focusIndex(chosen.target))
        assertEquals(0, listOf(earlier, film).focusIndex(chosen.target))
    }

    @Test
    fun focusPastFirstPageSurvivesInsertion() {
        val titles = (1L..80L).map { Tile(Destination.Film(it, null), "Фильм $it") }
        val selected = titles[65].target
        assertEquals(65, titles.focusIndex(selected))
        val extra = Tile(Destination.Film(123, null), "Новый фильм")
        assertEquals(66, (listOf(extra) + titles).focusIndex(selected))
    }

    @Test
    fun preferSpecificVariantOrLastPlayedCopy() {
        fun copy(id: Long, date: String?) = Choice(
            Entry(1, id, "Копия", Kind.VIDEO, id),
            null, null, null, null, null, null, null, false, null, date
        )
        val list = listOf(copy(1, null), copy(2, "2026-10-12T10:00:00Z"), copy(3, "2026-11-12T10:00:00Z"))
        assertEquals(3L, list.preferred()?.entry?.variantId)
        assertEquals(2L, list.preferred(2)?.entry?.variantId)
    }

    @Test
    fun durationsWithoutSecondsAndRussianLabels() {
        assertNull(durationLabel(null))
        assertEquals("2 ч 11 мин", durationLabel(7_919_000))
        assertEquals("52 мин", durationLabel(3_120_000))
        assertEquals("2 сезона", seasons(2))
        assertEquals("11 сезонов", seasons(11))
        assertEquals("21 серия", episodes(21))
        assertEquals("Спецвыпуски", seasonName(0))
    }

    @Test
    fun fileHeadingAllowsWrappingWithoutBreakingChannelLayouts() {
        assertEquals("Долгое путешествие 2025 DTS 5.1", fileHeading("Долгое.путешествие_2025.DTS.5.1.mkv"))
        assertEquals("Тест", fileHeading("Тест"))
        assertEquals(".mkv", fileHeading(".mkv"))
    }

    @Test
    fun badgesWrapByWidthIncludingGapsWithoutASevenItemLimit() {
        val formats = listOf("4K", "HEVC", "HDR10", "AAC", "AC3", "DTS", "FLAC", "PCM")
        val rows = badgeRows(formats, width = 13, gap = 1, maxRows = 3, String::length)
        assertEquals(listOf(formats.take(3), formats.subList(3, 6), formats.takeLast(2)), rows)
        assertEquals(emptyList<List<String>>(), badgeRows(emptyList(), 13, 1, 2, String::length))
    }

    @Test
    fun excessBadgesIncludeItemsDisplacedByTheCounter() {
        val labels = listOf("AAAA", "AAAA", "BBBB", "BBBB") + List(9) { "CC" }
        val rows = badgeRows(labels, width = 9, gap = 1, maxRows = 2, String::length)
        assertEquals(listOf(listOf("AAAA", "AAAA"), listOf("BBBB", "+10")), rows)
        assertEquals(
            listOf(listOf("long name"), listOf("A")),
            badgeRows(listOf("long name", "A"), 5, 1, 2, String::length)
        )
    }

    @Test
    fun stereoAndTwoChannelsShareOneBadgeWithoutGuessingSurroundLayouts() {
        val stereo = TrackInfo(1, "AAC", null, null, 2, true, false)
        val tracks = listOf(
            stereo,
            stereo.copy(layout = "stereo"),
            stereo.copy(layout = "2.0"),
            stereo.copy(codec = "AC-3", channels = null, layout = "stereo"),
            stereo.copy(codec = "Dolby Digital", layout = "2.0"),
            stereo.copy(channels = 6),
            stereo.copy(channels = 6, layout = "5.1(side)")
        )
        val video = Analysis(false, null, null, null, null, tracks, emptyList())
        assertEquals(listOf("AAC Стерео", "AC-3 Стерео", "AAC 6 кан.", "AAC 5.1"), video.badges())
    }

    @Test
    fun markChangesOnlyTheSelectedCopyAndCanBeRemovedWithoutPlaying() {
        val page = DetailPosition(Destination.Film(1, null))
        val file = Entry(1, 1, "Первая", Kind.VIDEO, 1)
        val first = Choice(file, null, null, null, null, null, null, null, false, WatchProgress(42_000, false))
        val second = first.copy(entry = file.copy(id = 2, variantId = 2))
        page.marks[1L] = true
        assertEquals(WatchProgress(0, true), page.updated(first).progress)
        assertEquals(second, page.updated(second))
        page.marks[1L] = false
        assertNull(page.updated(first).progress)
        assertEquals(second, page.updated(second))
    }

    @Test
    fun sourceFormatsRespectCroppedFramesLayoutAndExplicitAtmos() {
        val track = TrackInfo(1, "TrueHD", null, null, 8, true, false, "7.1")
        val analysis = Analysis(
            false, null, "HEVC", 3840, 1608, listOf(track, track), emptyList(),
            hdr10 = true, dolbyVision = true, dvProfile = 7
        )
        assertEquals(listOf("4K", "HEVC", "Dolby Vision 7", "HDR10", "TrueHD 7.1"), analysis.badges())
    }
}
