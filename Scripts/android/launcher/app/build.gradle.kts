plugins {
    id("com.android.application")
}

if (gradle.startParameter.taskNames.any { it.contains("release", ignoreCase = true) }) {
    val required = listOf("ASCNET_KEYSTORE", "ASCNET_KEYSTORE_PASSWORD", "ASCNET_KEY_ALIAS", "ASCNET_KEY_PASSWORD")
    val missing = required.filter { System.getenv(it).isNullOrBlank() }
    if (missing.isNotEmpty()) throw GradleException("Release signing configuration is missing: ${missing.joinToString()}")
    if (!file(System.getenv("ASCNET_KEYSTORE")).isFile) throw GradleException("Release signing configuration: keystore file not found.")
}

android {
    namespace = "jp.cradle.link"
    compileSdk = 35

    defaultConfig {
        applicationId = "jp.cradle.link"
        minSdk = 29
        targetSdk = 35
        versionCode = 38
        versionName = "1.3.10"
        // GitHub repository whose Releases the launcher updates from. Set in gradle.properties; override with -PupdateRepository=owner/name.
        resValue("string", "update_repository", project.property("updateRepository") as String)
    }
    buildFeatures {
        resValues = true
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
    testImplementation("junit:junit:4.13.2")
}
