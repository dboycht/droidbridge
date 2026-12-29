plugins {
    id("com.android.application") version "8.13.0"
    id("org.jetbrains.kotlin.android") version "2.1.20"
}

val productVersion = rootProject.file("../version.txt").readText().trim()
val (major, minor, patch) = productVersion.split(".").map(String::toInt)

// Keep the desktop and Android launchers on the same source artwork.
abstract class LauncherResources : DefaultTask() {
    @get:InputFile abstract val artwork: RegularFileProperty
    @get:OutputDirectory abstract val output: DirectoryProperty

    @TaskAction fun generate() {
        artwork.get().asFile.copyTo(output.file("drawable-nodpi/launcher_art.png").get().asFile, overwrite = true)
    }
}

androidComponents.onVariants { variant ->
    val task = tasks.register<LauncherResources>("prepare${variant.name.replaceFirstChar { it.uppercase() }}Launcher") {
        artwork.set(rootProject.file("../brand/droidbridge-app-icon.png"))
    }
    variant.sources.res?.addGeneratedSourceDirectory(task, LauncherResources::output)
}

android {
    namespace = "io.github.dboycht.droidbridge"
    compileSdk = 36

    defaultConfig {
        applicationId = "io.github.dboycht.droidbridge"
        minSdk = 29
        targetSdk = 36
        versionName = productVersion
        versionCode = major * 1000000 + minor * 1000 + patch
    }
    buildFeatures { buildConfig = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin { jvmToolchain(21) }
kotlin.compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17)

dependencies {
    testImplementation("junit:junit:4.13.2")
    implementation("androidx.activity:activity-ktx:1.10.1")
    val camera = "1.5.3"
    implementation("androidx.camera:camera-camera2:$camera")
    implementation("androidx.camera:camera-lifecycle:$camera")
    implementation("androidx.camera:camera-view:$camera")
}
