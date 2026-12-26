plugins {
    id("com.android.application")
}

if (gradle.startParameter.taskNames.any { it.contains("release", ignoreCase = true) }) {
    val required = listOf("ASCNET_KEYSTORE", "ASCNET_KEYSTORE_PASSWORD", "ASCNET_KEY_ALIAS", "ASCNET_KEY_PASSWORD")
    val missing = required.filter { System.getenv(it).isNullOrBlank() }
    if (missing.isNotEmpty()) throw GradleException("Release signing configuration is missing: ${missing.joinToString()}")
    if (!file(System.getenv("ASCNET_KEYSTORE")).isFile) throw GradleException("Release signing configuration: keystore file not found.")
}

abstract class BundleClientCdn : DefaultTask() {
    @get:InputFile abstract val source: RegularFileProperty
    @get:InputFile abstract val transport: RegularFileProperty
    @get:OutputDirectory abstract val destination: DirectoryProperty

    @TaskAction fun bundle() {
        val output = destination.file("clientcdn.py").get().asFile
        output.parentFile.mkdirs()
        source.get().asFile.copyTo(output, overwrite = true)
        transport.get().asFile.copyTo(destination.file("modctl.py").get().asFile, overwrite = true)
    }
}

androidComponents.onVariants { variant ->
    val bundle = tasks.register<BundleClientCdn>("bundle${variant.name.replaceFirstChar { it.uppercase() }}ClientCdn") {
        source.set(rootProject.layout.projectDirectory.file("../runtime/clientcdn.py"))
        transport.set(rootProject.layout.projectDirectory.file("../runtime/modctl.py"))
    }
    variant.sources.assets?.addGeneratedSourceDirectory(bundle, BundleClientCdn::destination)
}

android {
    namespace = "jp.cradle.link"
    compileSdk = 35

    defaultConfig {
        applicationId = "jp.cradle.link"
        minSdk = 29
        targetSdk = 35
        versionCode = 17
        versionName = "1.1.1.1"
        // GitHub repository whose Releases the launcher updates from. Set in gradle.properties; override with -PupdateRepository=owner/name.
        resValue("string", "update_repository", project.property("updateRepository") as String)
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        resValues = true
    }

    packaging {
        // The APK is downloaded from GitHub as is (no store recompresses it): compressed dex is about 1.9 MB smaller.
        dex {
            useLegacyPackaging = true
        }
    }

    signingConfigs {
        create("release") {
            val path = System.getenv("ASCNET_KEYSTORE")
            if (!path.isNullOrBlank()) storeFile = file(path)
            storePassword = System.getenv("ASCNET_KEYSTORE_PASSWORD")
            keyAlias = System.getenv("ASCNET_KEY_ALIAS")
            keyPassword = System.getenv("ASCNET_KEY_PASSWORD")
        }
    }
    buildTypes {
        getByName("release") {
            signingConfig = signingConfigs.getByName("release")
        }
    }
}

dependencies {
    implementation("com.android.tools.build:apksig:8.8.2")
    testImplementation("junit:junit:4.13.2")
}
