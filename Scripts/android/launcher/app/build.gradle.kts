plugins {
    id("com.android.application")
}

android {
    namespace = "jp.cradle.link"
    compileSdk = 35

    defaultConfig {
        applicationId = "jp.cradle.link"
        minSdk = 29
        targetSdk = 35
        versionCode = 1
        versionName = "0.1.0"
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
}
