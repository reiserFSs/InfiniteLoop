import javax.inject.Inject
import org.gradle.process.ExecOperations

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

abstract class BundleLocalRouter @Inject constructor(private val processes: ExecOperations) : DefaultTask() {
    @get:InputDirectory abstract val sources: DirectoryProperty
    @get:Internal abstract val sdk: DirectoryProperty
    @get:LocalState abstract val nativeBuild: DirectoryProperty
    @get:OutputDirectory abstract val destination: DirectoryProperty
    @get:OutputDirectory abstract val jniDestination: DirectoryProperty

    @TaskAction fun bundle() {
        val sdkRoot = sdk.get().asFile
        val toolchain = sdkRoot.resolve("ndk/27.2.12479018/build/cmake/android.toolchain.cmake")
        check(toolchain.isFile) { "Android NDK 27.2.12479018 is required to build the local router" }
        val suffix = if (System.getProperty("os.name").startsWith("Windows")) ".exe" else ""
        val sdkCmake = sdkRoot.resolve("cmake/3.22.1/bin/cmake" + suffix)
        val sdkNinja = sdkRoot.resolve("cmake/3.22.1/bin/ninja" + suffix)
        val cmake = if (sdkCmake.isFile) sdkCmake.absolutePath else "cmake"
        val native = nativeBuild.get().asFile
        val args = mutableListOf(cmake, "-S", sources.get().asFile.absolutePath, "-B", native.absolutePath,
            "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release", "-DANDROID_ABI=arm64-v8a",
            "-DANDROID_PLATFORM=android-29", "-DCMAKE_TOOLCHAIN_FILE=${toolchain.absolutePath}")
        if (sdkNinja.isFile) args.add("-DCMAKE_MAKE_PROGRAM=${sdkNinja.absolutePath}")
        processes.exec { commandLine(args) }
        processes.exec { commandLine(cmake, "--build", native.absolutePath, "--target", "red_tide", "red_tide_shield") }
        val output = destination.file("local-router/arm64-v8a/libred_tide.so").get().asFile
        output.parentFile.mkdirs()
        native.resolve("libred_tide.so").copyTo(output, overwrite = true)
        native.resolve("libred_tide_shield.so").copyTo(
            destination.file("local-router/arm64-v8a/libred_tide_shield.so").get().asFile,
            overwrite = true
        )
        processes.exec { commandLine(cmake, "--build", native.absolutePath, "--target", "red_tide_patch") }
        val jniOut = jniDestination.file("arm64-v8a/libred_tide_patch.so").get().asFile
        jniOut.parentFile.mkdirs()
        native.resolve("libred_tide_patch.so").copyTo(jniOut, overwrite = true)
    }
}

androidComponents.onVariants { variant ->
    val bundle = tasks.register<BundleClientCdn>("bundle${variant.name.replaceFirstChar { it.uppercase() }}ClientCdn") {
        source.set(rootProject.layout.projectDirectory.file("../runtime/clientcdn.py"))
        transport.set(rootProject.layout.projectDirectory.file("../runtime/modctl.py"))
    }
    variant.sources.assets?.addGeneratedSourceDirectory(bundle, BundleClientCdn::destination)
    val router = tasks.register<BundleLocalRouter>("bundle${variant.name.replaceFirstChar { it.uppercase() }}LocalRouter") {
        sources.set(rootProject.layout.projectDirectory.dir("../redtide"))
        sdk.set(androidComponents.sdkComponents.sdkDirectory)
        nativeBuild.set(layout.buildDirectory.dir("local-router/${variant.name}"))
    }
    variant.sources.assets?.addGeneratedSourceDirectory(router, BundleLocalRouter::destination)
    variant.sources.jniLibs?.addGeneratedSourceDirectory(router, BundleLocalRouter::jniDestination)
}

android {
    namespace = "jp.cradle.link"
    compileSdk = 35

    defaultConfig {
        applicationId = "jp.cradle.link"
        minSdk = 29
        targetSdk = 35
        versionCode = 18
        versionName = "1.1.1.2"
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
        // The app has no lib/ folder: this only stops the packager storing every "*.so" uncompressed, which also hit the
        // local-router libraries under assets/ (read as streams, never mapped): 1.4 MB stored, about 0.5 MB compressed.
        jniLibs {
            useLegacyPackaging = true
        }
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
