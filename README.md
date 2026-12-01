# FaceHR

Prototyp aplikacji mierzącej tętno kamerą — bez dotykania czujnika. Wersja na Windows (WPF) i na Androida, ze wspólną częścią obliczeniową w .NET.

> To projekt poglądowy. **Nie jest wyrobem medycznym** i nie służy do diagnozowania.

## Co potrafi

| Tryb | Gdzie | Jak działa | Stan |
|---|---|---|---|
| Twarz | Windows, Android | Średni kolor skóry twarzy → algorytm POS → pik widma | Sprawdzony na kilku nagraniach jednej osoby; odczyt zgodny z opaską |
| Ekran | Windows | Twarze widoczne na monitorze (rozmowa wideo, film): ramka wokół każdej i tętno przy ramce, do 10 twarzy naraz | Nowy, niesprawdzony z odniesieniem: działa technicznie, ale obraz po kompresji wideo niesie dużo słabszy sygnał niż kamera i odczytom nie należy jeszcze ufać |
| Palec | Android | Jasność obrazu przy palcu na tylnym aparacie, z latarką lub bez | Po dodaniu blokady ekspozycji stabilny odczyt przez ok. 80% czasu w jednym dłuższym zapisie |
| Dźwięk | Android | Tony serca z mikrofonu przyłożonego do klatki piersiowej lub szyi | Eksperymentalny; przy klatce piersiowej działa, przy szyi słabo. Tętno powyżej 120/min wymaga przełącznika „Po wysiłku” |
| Oddech | Windows, Android (tryb Twarz) | Połączenie pięciu sygnałów: odcień skóry, siła i częstotliwość pulsu, ruch twarzy | Eksperymentalny: dobry przy 6–10 oddechach/min, zawodny przy ok. 15/min |

## Struktura

- `FaceHR.Core` — obliczenia niezależne od platformy: estymacja tętna (`PulseEstimator`), ocena wiarygodności i wygładzanie (`PulseTracker`), śledzenie tętna przez kolejne widma (`PulseRidgeTracker`), przebieg pomiaru (`MeasurementSession`), oddech (`RespirationEstimator`), dźwięk serca (`SoundPulse`), zapis i odczyt pomiarów (`SessionRecorder`, `SessionLog`).
- `FaceHR.App` — aplikacja na Windows (WPF): kamera przez OpenCvSharp, wykrywanie twarzy modelem YuNet, tryb „Ekran” (`ScreenGrabber`, `MultiFacePipeline`, `FaceOverlay`).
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
- `*_screen_samples.csv`, `*_screen_estimates.csv` — tryb „Ekran”: to samo co wyżej, ale z numerem twarzy w każdym wierszu i bez stref; nieruchome obrazy twarzy nie są zapisywane. Próbki jednej twarzy wczytuje `SessionLog.ReadFaceSamples`.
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

Opcja „Pokaż mapę pulsu” pokazuje, które części twarzy niosą sygnał tętna (`PulseMap`). Mierzony obszar jest dzielony na 10 × 12 pól; dla każdego liczony jest ten sam sygnał co dla całości, a potem jego zgodność (korelacja, 0..1) z pulsem całego obszaru zawężonym do okolicy bieżącego tętna. Pola o zgodności powyżej 0,3 są podświetlane na niebiesko, tym mocniej, im jest wyższa; w szczegółach widać, jaka część pól ma zgodność co najmniej 0,5. Pojedynczych pikseli nie da się tak ocenić — mają za dużo szumu. Mapa potrzebuje ok. 6 s i nieruchomej twarzy, ma sens tylko przy pewnym odczycie i nie wpływa na wynik: liczenie tętna z samych „najlepszych” pól wzmacniałoby także błędny odczyt.

Opcja „Zablokuj ekspozycję kamery” zamraża ekspozycję na bieżącej wartości (po 3 s od startu), żeby automatyka kamery nie dokładała do koloru skóry własnych skoków; po zatrzymaniu pomiaru automatyka jest przywracana. Balans bieli zostaje automatyczny: na kamerze testowej jego wyłączenie nie zamrażało bieżącej barwy, tylko przestawiało kamerę na stałe 4600 K — obraz robił się wyraźnie zimniejszy (R/G z ok. 1,3 na 0,87), skóra wypadała poza zakres maski i pomiar liczył średnią z całego obszaru, razem z oczami i brwiami. Wpływ samej blokady ekspozycji na jakość pomiaru nie został jeszcze zmierzony.

Na czas pomiaru OpenCV pracuje na jednym wątku: wykrywanie twarzy rozłożone na 16 wątków trwało tyle samo (ok. 8 ms na klatkę), a zużywało 82 ms czasu procesora zamiast 8.

Rozdzielczość obrazu z kamery można wybrać: domyślne 640×480 bez kompresji albo 1280×720. Na kamerze testowej (wbudowana w laptopa, nie oddaje więcej niż 1280×720) wyższa rozdzielczość przy 30 kl./s jest dostępna tylko jako MJPG — bez kompresji kamera oddaje ją z 10 kl./s — więc ten tryb służy do porównań, czy dodatkowe piksele są warte kompresji.

Gdy sygnał jest słaby, obie aplikacje podają najbardziej prawdopodobną przyczynę zamiast ogólnej rady (`MeasurementHints`): za ciemno, kamera zwolniła z braku światła, twarz prześwietlona, twarz za mała w kadrze, ruch głowy (ten ostatni tylko na Windows). Po zatrzymaniu pomiaru aplikacja na Windows pokazuje podsumowanie: czas, tętno średnie i skrajne, udział pewnych odczytów. Aplikacja na Androida ma taki sam wykres tętna z ostatnich 5 minut.

## Tryb „Ekran”: twarze na monitorze

W polu „Źródło obrazu” obok kamer są monitory. Po wybraniu monitora i kliknięciu Start aplikacja:

1. Przechwytuje obraz monitora ok. 30 razy na sekundę przez DXGI Desktop Duplication (ok. 5 ms na klatkę Full HD); gdy to niemożliwe — wolniejszą metodą GDI.
2. Co ćwierć sekundy, w osobnym wątku, szuka twarzy modelem YuNet na obrazie pomniejszonym do 640 pikseli szerokości i przypisuje wykrycia do śledzonych twarzy (`FaceTrackSet`) — każda ma stały numer, dopóki jest widoczna albo znika najwyżej na 4 s. Śledzonych jest do 10 największych twarzy o szerokości co najmniej 48 pikseli.
3. Dla każdej twarzy prowadzi osobny pomiar tym samym torem co przy kamerze (`MeasurementSession`), ale z ostrzejszym warunkiem wiarygodności: liczba pochodzi wyłącznie ze śledzenia tętna (bez wstępnej oceny pojedynczych okien, więc pierwszy odczyt może pojawić się po ok. 16–20 s) i wymaga siły ścieżki co najmniej 10 zamiast 5,5.
4. Rysuje na ekranie ramkę wokół każdej twarzy i podpis nad nią: czas do pierwszego odczytu, a potem tętno w jednym z trzech kolorów (`FaceOverlay`, `ReadingTrust`): zielone, gdy odczyt jest pewny (siła ścieżki co najmniej 10); pomarańczowe ze znakiem zapytania, gdy jest niepewny (siła od 5,5 do 10 albo podtrzymana ostatnia pewna wartość); czerwone ze znakiem zapytania, gdy sygnał jest bardzo słaby (siła poniżej 5,5). Pomarańczowej i czerwonej liczby nie należy traktować jak pomiaru — to wartość, którą akurat wskazuje śledzenie, a na nagraniach takie wartości w dużej części były szumem. Ramki to małe przezroczyste okienka, które przepuszczają kliknięcia i są wyłączone z przechwytywania ekranu — nie trafiają więc ani do mierzonego obrazu, ani na zrzuty i udostępniany ekran.

Nieruchomy obraz twarzy (zdjęcie na stronie, awatar, zatrzymany film) daje co do bitu ten sam kolor w każdej klatce; taka twarz dostaje tylko cienką szarą ramkę bez podpisu (`StillImageGuard`). Okno aplikacji pokazuje w tym trybie listę twarzy zamiast podglądu, a duży wynik i wykresy dotyczą największej z mierzonych twarzy. Można je zminimalizować.

Obciążenie na laptopie z 16 wątkami, zmierzone przy 6 twarzach: przechwytywanie i pomiar ok. 45% jednego rdzenia, ramki od ok. 5% (rozmowa, twarze prawie nieruchome) do ok. 20% (twarze w ruchu).

Skąd ostrzejszy warunek: kompresja wideo usuwa dużą część drobnych zmian koloru skóry, z których liczony jest puls. W czterominutowym nagraniu okna rozmowy (twarze o szerokości 100–160 pikseli, 24 twarze śledzone dłużej niż 10 s) średni SNR większości twarzy wynosił ok. −2 dB. Z progiem jak przy kamerze liczba pojawiała się w 29% estymacji, a ponad jedna czwarta tych odczytów leżała dalej niż 6/min od mediany tej samej twarzy — to szum, nie puls. Z progiem 10 liczba pojawia się w 2,4% estymacji, tylko u trzech twarzy ze średnim SNR powyżej 2,5 dB, i jest spójna (np. 65–67/min przez pół minuty). W drugim nagraniu, na którym progu nie dobierano (4 min 44 s), było to odpowiednio 32% estymacji z 22% niespójnych przy zwykłym progu oraz 3,3% z 12% niespójnych przy progu 10 — ostrzejszy warunek ogranicza fałszywe odczyty, ale ich nie usuwa.

W tych nagraniach twarze często dostawały nowy numer (42–106 numerów w cztery–sześć minut), a z nim pomiar zaczynał się od nowa. Większość „nowych” twarzy pojawiała się w miejscu, w którym do 2,5 s wcześniej zniknęła inna, a co trzeci–czwarty numer żył krócej niż 2 s — to były chwilowe braki wykrycia i przypadkowe wykrycia, nie nowe osoby. Dlatego `FaceTrackSet` podtrzymuje niewykrytą twarz przez 4 s w ostatnim położeniu (pomiar trwa, ramka znika po 1 s), do podtrzymania przyjmuje także wykrycia o niskiej pewności (od 0,5), a nową twarz zakłada dopiero po dwóch pewnych wykryciach (od 0,8).

Czego ten tryb nie gwarantuje: żaden odczyt z ekranu nie był dotąd porównany z rzeczywistym tętnem osoby na obrazie, a próg dobrano na jednym nagraniu. W typowym oknie rozmowy z wieloma małymi twarzami większość osób nie dostanie odczytu wcale. Treści chronione (DRM) są w przechwyconym obrazie czarne. Tętno innych osób to dane o ich zdrowiu: tryb jest przeznaczony do własnych prób albo do użycia za zgodą osób na ekranie.

## Ograniczenia

- Parametry strojone na nagraniach jednej osoby, z jednej kamerki i jednego telefonu (Galaxy S10e).
- Ruch głowy, mówienie i nierówne światło pogarszają pomiar; w trakcie ruchu aplikacja pokazuje ostatnią pewną wartość.
- Pomiar oddechu potrafi pokazać liczbę także wtedy, gdy przed kamerą nie ma oddychającej osoby.

## Składniki zewnętrzne

- Model wykrywania twarzy YuNet (`FaceHR.App/Models/face_detection_yunet_2023mar.onnx`) z [opencv_zoo](https://github.com/opencv/opencv_zoo), licencja MIT.
- OpenCvSharp, MathNet.Numerics, AndroidX CameraX, Google ML Kit Face Detection — przez NuGet.
