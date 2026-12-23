import com.android.build.api.variant.HostTestBuilder
import java.time.Instant
import java.util.Locale

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

// Готовые композиции остаются локальными. Чистая сборка использует однотонный фон.
abstract class PackageWalls : DefaultTask() {
    @get:Inject
    abstract val runner: ExecOperations

    @get:InputFiles
    @get:PathSensitive(PathSensitivity.NAME_ONLY)
    abstract val images: ConfigurableFileCollection

    @get:OutputDirectory
    abstract val assets: DirectoryProperty

    @TaskAction
    fun encodeImages() {
        val walls = assets.get().asFile
        for (name in listOf("Start", "Connection")) {
            val source = images.files.firstOrNull { it.name == "$name-background-4K.png" }
            val target = walls.resolve("$name.jpg")
            if (source == null) {
                target.delete()
                continue
            }
            // Сохраняем 4K. JPEG допускает уменьшение прямо в декодере на Full HD.
            runner.exec {
                commandLine(
                    "ffmpeg", "-nostdin", "-v", "error", "-y", "-i", source,
                    "-frames:v", "1", "-pix_fmt", "yuvj444p", "-q:v", "1", target
                )
            }
        }
    }
}

val packageWalls by tasks.registering(PackageWalls::class) {
    assets.set(layout.buildDirectory.dir("generated/launchWalls"))
    images.from(
        rootProject.fileTree("../temp/tv-design/connection-final") {
            include("Start-background-4K.png", "Connection-background-4K.png")
        }
    )
}

abstract class GenerateDemo : Exec() {
    @get:OutputDirectory
    abstract val assets: DirectoryProperty
}

val generateDemo by tasks.registering(GenerateDemo::class) {
    assets.set(layout.buildDirectory.dir("generated/demoAssets"))
    val captions = temporaryDir.resolve("demo.srt")
    doFirst {
        val sample = assets.get().file("sample.mkv").asFile
        sample.parentFile.mkdirs()
        captions.parentFile.mkdirs()
        fun stamp(s: Int) = "00:%02d:%02d".format(Locale.ROOT, s / 60, s % 60)
        captions.writeText(
            (0 until 1350 step 5).joinToString("\n") { s ->
                "${s / 5 + 1}\n${stamp(s)},000 --> ${stamp(s + 5)},000\nПроверка • ${stamp(s)}\n"
            }
        )
        commandLine(
            "ffmpeg", "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=s=320x180:r=4:d=1350",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=16000:duration=1350",
            "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=16000:duration=1350",
            "-i", captions, "-map", "0", "-map", "1", "-map", "2", "-map", "3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "16", "-crf", "27",
            "-c:a", "aac", "-b:a", "24k", "-af", "volume=0.15", "-c:s", "srt",
            "-metadata:s:a:0", "title=440 Гц", "-metadata:s:a:1", "title=660 Гц",
            "-metadata:s:s:0", "language=rus", "-disposition:s:0", "default", sample
        )
    }
}

// Контрольная сборка для сравнения перемотки на одном устройстве.
val media3Version = "1.12.0-rc01"
val versionFile = rootProject.layout.projectDirectory.file("../version.txt")
val cinplexVersion = providers.fileContents(versionFile).asText.get().trim()
val privateWalls = providers.gradleProperty("privateWalls").orNull == "true"
val seekBufferMs = providers.gradleProperty("seekBufferMs").orElse("500").get().toInt()
require(seekBufferMs in setOf(300, 500, 1000))

android {
    namespace = "dev.cinplex.tv"
    compileSdk = 37

    defaultConfig {
        applicationId = "dev.cinplex.tv"
        minSdk = 26
        targetSdk = 36
        versionCode = 3
        versionName = cinplexVersion
        buildConfigField("String", "BUILD_STAMP", "\"${Instant.now().toEpochMilli()}\"")
        buildConfigField("int", "SEEK_BUFFER_MS", seekBufferMs.toString())
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    androidResources { noCompress += "mkv" }
}

androidComponents.beforeVariants { variant ->
    variant.hostTests.getValue(HostTestBuilder.UNIT_TEST_TYPE).enable = true
}

androidComponents.onVariants { variant ->
    if (variant.buildType == "debug" || privateWalls) {
        variant.sources.assets?.addGeneratedSourceDirectory(packageWalls, PackageWalls::assets)
    }
    if (variant.buildType == "debug") {
        variant.sources.assets?.addGeneratedSourceDirectory(generateDemo, GenerateDemo::assets)
    }
}

// Стенд с временной SQLite нужен только для совместной проверки на Windows.
tasks.withType<Test>().configureEach {
    if (providers.gradleProperty("checkServer").isPresent) {
        val config = if (name.contains("Release")) "Release" else "Debug"
        val bin = rootProject.file("../server/Cinplex.PlaybackCheck/bin/$config/net10.0-windows")
        systemProperty("cinplex.check", bin.resolve("Cinplex.PlaybackCheck.dll").absolutePath)
        outputs.upToDateWhen { false }
    } else {
        exclude("**/ServerContractTest.class")
    }
}

kotlin { jvmToolchain(17) }

dependencies {
    implementation(platform("androidx.compose:compose-bom:2025.10.01"))
    implementation("androidx.activity:activity-compose:1.11.0")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.4")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.ui:ui-tooling-preview")
    debugImplementation("androidx.compose.ui:ui-tooling")
    implementation("androidx.tv:tv-material:1.0.1")
    implementation("androidx.media3:media3-exoplayer:$media3Version")
    implementation("androidx.media3:media3-ui:$media3Version")
    // Используем только LibDovi (JNI). Версию Media3 и выбор декодера задаёт Cinplex.
    implementation("com.suyashbelekar:exoplayerhdrutils:0.4.1") {
        isTransitive = false
    }
    implementation("com.google.code.gson:gson:2.11.0") {
        exclude(group = "com.google.errorprone", module = "error_prone_annotations")
    }
    testImplementation("junit:junit:4.13.2")
}
