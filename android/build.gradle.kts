plugins {
    id("com.android.application") version "8.9.2" apply false
    kotlin("android") version "2.1.20" apply false
    kotlin("jvm") version "2.1.20" apply false
    kotlin("plugin.serialization") version "2.1.20" apply false
    id("org.jetbrains.kotlin.plugin.compose") version "2.1.20" apply false
    id("io.gitlab.arturbosch.detekt") version "1.23.8"
}

detekt {
    source.setFrom("app/src", "core/src")
    config.setFrom("config/detekt.yml")
    buildUponDefaultConfig = true
    basePath = rootDir.absolutePath
}
