package dev.cinplex.tv

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.tv.material3.Text

@Composable
internal fun About(close: () -> Unit) {
    var licenses by remember { mutableStateOf(false) }
    val focus = remember { FocusRequester() }
    Dialog(
        onDismissRequest = { if (licenses) licenses = false else close() },
        properties = DialogProperties(usePlatformDefaultWidth = false)
    ) {
        Column(
            Modifier.width(540.dp).background(Night, RoundedCornerShape(16.dp)).padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)
        ) {
            if (licenses) {
                Text("Лицензии и уведомления", fontSize = 23.sp)
                LicenseTexts(Modifier.focusRequester(focus))
                Text("↑ ↓ Прокрутка     Назад — о программе", fontSize = 14.sp, color = Lilac)
            } else {
                Text("Cinplex · ${BuildConfig.VERSION_NAME}", fontSize = 25.sp)
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(18.dp)
                ) {
                    Image(painterResource(R.drawable.tmdb), "TMDB")
                    Text(
                        "This product uses TMDB and the TMDB APIs but is not endorsed, " +
                            "certified, or otherwise approved by TMDB.",
                        fontSize = 15.sp,
                        lineHeight = 20.sp
                    )
                }
                Text(
                    "Другие источники сведений и изображений — ПоискКино, Kinopoisk API Unofficial и Викиданные.",
                    fontSize = 15.sp,
                    lineHeight = 20.sp
                )
                MenuButton("Лицензии и уведомления", Modifier.focusRequester(focus)) { licenses = true }
                MenuButton("Закрыть") { close() }
            }
        }
        LaunchedEffect(licenses) { focus.requestFocus() }
    }
}

@Composable
private fun LicenseTexts(modifier: Modifier) {
    val assets = LocalContext.current.assets
    val scroll = rememberScrollState()
    val files = remember { listOf("components.txt", "LICENSE", "posters.txt", "dolby-vision.txt", "Apache-2.0.txt") }
    Column(
        modifier.height(312.dp).onPreviewKeyEvent {
            val direction = when (it.key) {
                Key.DirectionDown -> 1
                Key.DirectionUp -> -1
                else -> return@onPreviewKeyEvent false
            }
            if (it.type == KeyEventType.KeyDown) scroll.dispatchRawDelta(direction * scroll.viewportSize / 4f)
            true
        }.focusable().verticalScroll(scroll),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        for (file in files) {
            val text = remember(file) { assets.open("licenses/$file").bufferedReader().use { it.readText() } }
            Text(file, fontSize = 15.sp, color = Lilac)
            Text(text, fontSize = 14.sp, lineHeight = 19.sp)
        }
    }
}
