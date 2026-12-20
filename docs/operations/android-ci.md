# Android CI SDK setup

The mobile CI continues to use setup-android v3, Java 17 and the checked-in Gradle wrapper. The action's default packages include the removed SDK `tools` package. An explicit supported package list now requests only platform-tools, Android platform 36 and build-tools 35.0.0, the default required by Android Gradle Plugin 8.10.1.

The app uses compileSdk and targetSdk 36 to match Play build 30. The minimum SDK, flavors and signing configuration remain unchanged. The runner's existing SDK is usable, but the explicit setup also installs these components if they are absent. No obsolete `tools` package is requested.

CI still executes the shared, composeApp and androidApp unit-test tasks and assembles `androidApp:assembleLocalDebug`. The Play/internal publishing workflow uses the same supported SDK package list; its signing, track and release behavior remain unchanged.

Sources: [setup-android action inputs](https://github.com/android-actions/setup-android/blob/v3/action.yml), [Android Gradle Plugin 8.10 compatibility](https://developer.android.com/build/releases/past-releases/agp-8-10-0-release-notes).
