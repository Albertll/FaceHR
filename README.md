# FaceHR

Prototyp aplikacji mierzącej tętno kamerą — bez dotykania czujnika. Wersja na Windows (WPF) i na Androida, ze wspólną częścią obliczeniową w .NET.

> To projekt poglądowy. **Nie jest wyrobem medycznym** i nie służy do diagnozowania.

## Co potrafi

| Tryb | Gdzie | Jak działa | Stan |
|---|---|---|---|
| Twarz | Windows, Android | Średni kolor skóry twarzy → algorytm POS → pik widma | Sprawdzony na kilku nagraniach jednej osoby; odczyt zgodny z opaską |
| Palec | Android | Jasność obrazu przy palcu na tylnym aparacie, z latarką lub bez | Po dodaniu blokady ekspozycji stabilny odczyt przez ok. 80% czasu w jednym dłuższym zapisie |
| Dźwięk | Android | Tony serca z mikrofonu przyłożonego do klatki piersiowej lub szyi | Eksperymentalny; przy klatce piersiowej działa, przy szyi słabo. Tętno powyżej 120/min wymaga przełącznika „Po wysiłku” |
| Oddech | Windows, Android (tryb Twarz) | Połączenie pięciu sygnałów: odcień skóry, siła i częstotliwość pulsu, ruch twarzy | Eksperymentalny: dobry przy 6–10 oddechach/min, zawodny przy ok. 15/min |

## Struktura

- `FaceHR.Core` — obliczenia niezależne od platformy: estymacja tętna (`PulseEstimator`), ocena wiarygodności i wygładzanie (`PulseTracker`), przebieg pomiaru (`MeasurementSession`), oddech (`RespirationEstimator`), dźwięk serca (`SoundPulse`), zapis i odczyt pomiarów (`SessionRecorder`, `SessionLog`).
- `FaceHR.App` — aplikacja na Windows (WPF): kamera przez OpenCvSharp, wykrywanie twarzy modelem YuNet.
- `FaceHR.Mobile` — aplikacja na Androida (.NET for Android): kamera przez CameraX, wykrywanie twarzy przez ML Kit, mikrofon przez `AudioRecord`.
- `FaceHR.Tests` — testy xUnit na sygnałach syntetycznych.

## Wymagania

- .NET SDK 10
- Windows: kamerka internetowa
- Android: workload `maui-android`, Android SDK i JDK 17 lub nowszy

## Uruchamianie na Windows

```powershell
dotnet run --project FaceHR.App
```

Testy:

```powershell
dotnet test FaceHR.Tests
```

## Budowanie i instalacja na Androidzie

Workload instaluje się raz, w terminalu z uprawnieniami administratora:

```powershell
dotnet workload install maui-android
```

Android SDK i JDK można pobrać mechanizmem .NET (wymaga akceptacji licencji Android SDK):

```powershell
dotnet build FaceHR.Mobile -t:InstallAndroidDependencies -f net10.0-android "-p:AndroidSdkDirectory=$env:LOCALAPPDATA\Android\Sdk" "-p:JavaSdkDirectory=$env:LOCALAPPDATA\Android\jdk" -p:AcceptAndroidSdkLicenses=True
```

Projekt sam znajduje SDK i JDK w tych folderach. Budowanie kompletnego pliku APK i instalacja na telefonie podłączonym przez USB (z włączonym debugowaniem):

```powershell
dotnet build FaceHR.Mobile -c Debug -p:EmbedAssembliesIntoApk=true
```

```powershell
& "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe" install -r --no-incremental FaceHR.Mobile\bin\Debug\net10.0-android\com.facehr.mobile-Signed.apk
```

Standardowe `dotnet build -t:Install` (szybkie wdrażanie) zrywało połączenie USB na telefonie testowym, stąd powyższe obejście.

## Zapisy pomiarów

Obie aplikacje mogą zapisywać pomiar do plików CSV — same liczby, bez obrazu i bez dźwięku:

- `*_samples.csv` — jedna linia na klatkę: czas, średni kolor skóry, położenie mierzonego obszaru, kolor czoła i policzków.
- `*_estimates.csv` — dwie linie na sekundę: stan, tętno surowe i pokazane, SNR, próg, oddech.
- `*_sound_envelope.csv`, `*_sound_estimates.csv` — tryb Dźwięk: obwiednia głośności w paśmie 25–150 Hz i odczyty.

Na Windows trafiają do folderu `logs` obok pliku rozwiązania (pominiętego w repozytorium), na Androidzie do `Android/data/com.facehr.mobile/files/logs`. Zapisy można odtworzyć z innymi ustawieniami przez `SessionLog.Replay`.

## Jak liczone jest tętno z twarzy

1. Wykrycie twarzy i wybór obszaru czoła i policzków; piksele niebędące skórą odrzucane zakresem w YCrCb, który dopasowuje się do odcienia skóry w bieżącym świetle (`SkinTone`).
2. Średni kolor R, G, B z każdej klatki, przepróbkowany do 30 Hz.
3. Algorytm POS (Wang i in., 2017) na odcinkach 1,6 s, z wyrównaniem siły odcinków, żeby krótki ruch nie zagłuszał całego okna.
4. Filtr pasmowy 0,7–3 Hz i widmo z okna 12 s; tętno to częstotliwość najsilniejszego piku.
5. Odczyt jest przyjmowany, gdy pik jest wyraźny (próg SNR zależny od długości okna) albo gdy jest nieco słabszy, ale zgodny z już pokazywanym tętnem. Pokazywana wartość to mediana z pięciu przyjętych odczytów.

Aplikacja na Windows pokazuje też panel diagnostyki: SNR i próg, rozrzut ostatnich odczytów, zmianę tętna w ostatnich 12 s, zgodność stref twarzy, powtarzalność przebiegu, pokrycie skórą i ruch twarzy. Te parametry nie wpływają na wynik.

## Ograniczenia

- Parametry strojone na nagraniach jednej osoby, z jednej kamerki i jednego telefonu (Galaxy S10e).
- Ruch głowy, mówienie i nierówne światło pogarszają pomiar; w trakcie ruchu aplikacja pokazuje ostatnią pewną wartość.
- Pomiar oddechu potrafi pokazać liczbę także wtedy, gdy przed kamerą nie ma oddychającej osoby.

## Składniki zewnętrzne

- Model wykrywania twarzy YuNet (`FaceHR.App/Models/face_detection_yunet_2023mar.onnx`) z [opencv_zoo](https://github.com/opencv/opencv_zoo), licencja MIT.
- OpenCvSharp, MathNet.Numerics, AndroidX CameraX, Google ML Kit Face Detection — przez NuGet.
