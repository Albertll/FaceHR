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

- `FaceHR.Core` — obliczenia niezależne od platformy: estymacja tętna (`PulseEstimator`), ocena wiarygodności i wygładzanie (`PulseTracker`), śledzenie tętna przez kolejne widma (`PulseRidgeTracker`), przebieg pomiaru (`MeasurementSession`), oddech (`RespirationEstimator`), dźwięk serca (`SoundPulse`), zapis i odczyt pomiarów (`SessionRecorder`, `SessionLog`).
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

- `*_samples.csv` — jedna linia na klatkę: czas, średni kolor skóry, położenie mierzonego obszaru oraz — do porównań — kolor czoła, policzków i wariantów głównego obszaru (szerszy, z otoczeniem twarzy, ze ściślejszą maską skóry, a na Windows także z maską o niższej rozdzielczości i z obszaru zaczepionego o punkty twarzy).
- `*_estimates.csv` — dwie linie na sekundę: stan, tętno surowe i pokazane, SNR, próg, oddech, odczyt i siła ścieżki ze śledzenia.
- `*_summary.txt` — na Windows, po zatrzymaniu pomiaru: jedno zdanie podsumowania.
- `*_sound_envelope.csv`, `*_sound_estimates.csv` — tryb Dźwięk: obwiednia głośności w paśmie 25–150 Hz i odczyty.

Na Windows trafiają do folderu `logs` obok pliku rozwiązania (pominiętego w repozytorium), na Androidzie do `Android/data/com.facehr.mobile/files/logs`. Zapisy można odtworzyć z innymi ustawieniami przez `SessionLog.Replay`.

## Jak liczone jest tętno z twarzy

1. Wykrycie twarzy i wybór obszaru czoła i policzków; piksele niebędące skórą odrzucane zakresem w YCrCb, który dopasowuje się do odcienia skóry w bieżącym świetle (`SkinTone`).
2. Średni kolor R, G, B z każdej klatki, przepróbkowany do 30 Hz.
3. Algorytm POS (Wang i in., 2017) na odcinkach 1,6 s, z wyrównaniem siły odcinków, żeby krótki ruch nie zagłuszał całego okna.
4. Filtr pasmowy 0,7–3 Hz i widmo z okna 12 s; tętno to częstotliwość najsilniejszego piku.
5. Przez pierwsze ok. 10 s po pierwszej estymacji każde okno oceniane jest osobno (`PulseTracker`): odczyt jest przyjmowany, gdy pik jest wyraźny (próg SNR zależny od długości okna) albo gdy jest nieco słabszy, ale zgodny z już pokazywanym tętnem; pokazywana wartość to mediana z pięciu przyjętych odczytów.
6. Potem wynik przejmuje śledzenie (`PulseRidgeTracker`): tętno prowadzone jest jako gładka ścieżka przez kolejne widma i podawane z ok. 3 s opóźnienia. Pojedyncze widmo bywa zaszumione, ale puls zmienia się powoli, więc prawdziwy pik układa się w ciągłą linię, a przypadkowe — nie. Liczba jest pokazywana, gdy ścieżka jest wyraźna (siła co najmniej 5,5), i zostaje na ekranie jeszcze 5 s po ostatnim pewnym odczycie.

Na 118 minutach nagrań z jednego dnia sesja ze śledzeniem pokazywała liczbę przez 87% czasu (bez śledzenia 81%), a błędną o więcej niż 6/min — w 1,9% tego czasu (bez śledzenia 7,7%). Odniesieniem był przebieg tętna wyznaczony z całego nagrania podobną metodą, więc te odsetki są dla śledzenia nieco zaniżone; w jednoczesnym pomiarze komputerem i telefonem, ocenianym przebiegiem z drugiego urządzenia, samo śledzenie myliło się w 2–3% czasu, a ocena pojedynczych okien w 4–6%. Tryb „Palec” zostaje przy ocenie pojedynczych okien, bo śledzenie nie było na nim sprawdzane.

Aplikacja na Windows rysuje wykres tętna z ostatnich 5 minut ze słabo widoczną linią jakości sygnału w tle. Pokazuje też panel diagnostyki: SNR i próg, rozrzut ostatnich odczytów, zmianę tętna w ostatnich 12 s, zgodność stref twarzy, powtarzalność przebiegu, pokrycie skórą i ruch twarzy. Te parametry nie wpływają na wynik. Obok przebiegu pulsu jest tabela wariantów pomiaru (obecny obszar, szeroki, otoczenie twarzy, ścisła maska skóry w pełnej i w czterokrotnie niższej rozdzielczości, obszar zaczepiony o punkty twarzy oraz obecny obszar bez śledzenia): każdy liczy tętno własnym torem, żeby dało się porównać na żywo, który radzi sobie najlepiej; duży wynik pochodzi zawsze z obecnego.

Gdy sygnał jest słaby, obie aplikacje podają najbardziej prawdopodobną przyczynę zamiast ogólnej rady (`MeasurementHints`): za ciemno, kamera zwolniła z braku światła, twarz prześwietlona, twarz za mała w kadrze, ruch głowy (ten ostatni tylko na Windows). Po zatrzymaniu pomiaru aplikacja na Windows pokazuje podsumowanie: czas, tętno średnie i skrajne, udział pewnych odczytów. Aplikacja na Androida ma taki sam wykres tętna z ostatnich 5 minut.

## Ograniczenia

- Parametry strojone na nagraniach jednej osoby, z jednej kamerki i jednego telefonu (Galaxy S10e).
- Ruch głowy, mówienie i nierówne światło pogarszają pomiar; w trakcie ruchu aplikacja pokazuje ostatnią pewną wartość.
- Pomiar oddechu potrafi pokazać liczbę także wtedy, gdy przed kamerą nie ma oddychającej osoby.

## Składniki zewnętrzne

- Model wykrywania twarzy YuNet (`FaceHR.App/Models/face_detection_yunet_2023mar.onnx`) z [opencv_zoo](https://github.com/opencv/opencv_zoo), licencja MIT.
- OpenCvSharp, MathNet.Numerics, AndroidX CameraX, Google ML Kit Face Detection — przez NuGet.
