# Specyfikacja Manifestu Moda i Katalogu Gier LibreHaptics (`Schema v3`)

Dokument definiuje deklaratywny format JSON obsługiwany przez **LibreHaptics Player Lite (Meta Quest Standalone)** oraz repozytorium katalogu **`LibreHaptics-Catalog`**.

Cała logika **wykrywania instalacji**, **odczytu lokalnej wersji**, **instalacji / reinstalacji / aktualizacji** oraz **odinstalowania** jest sterowana wyłącznie z pliku JSON — aplikacja nie zawiera żadnego hardcodowania ścieżek ani typów konkretnych gier.

---

## 1. Architektura katalogu (`LibreHaptics-Catalog`) i źródeł plików

### Tryb główny (zalecany): gotowe wpisy inline z GitHub Releases (1 żądanie HTTP)

Domyślny adres katalogu w `PlayerConfig`:
```text
https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json
```
*(Obsługiwany jest także alias `quest-games.json` — ten sam format Schema v3).*

Zalecany przepływ pracy z generatorem `LibreHaptics-Catalog`:
1. Każde repozytorium moda (np. `standalone-Lambda1VR`, `mod-questcraft`) przechowuje **szablon manifestu** `librehaptics-mod.json`, w którym kroki instalacyjne określają wzorzec nazwy pliku w GitHub Releases przez **`assetPattern`** (np. `"Lambda1VR-*-arm64.apk"`).
2. Pliki binarne (`.apk`, `.jar`, `.zip`, `.lhfxpack`) są publikowane wyłącznie jako załączniki **GitHub Releases** — **nigdy nie trafiają do drzewa Git (`dist/`)**.
3. Workflow generatora w repozytorium **`LibreHaptics-Catalog`** przy nowym wydaniu:
   - pobiera metadane najnowszego Release z GitHub API,
   - dopasowuje assety według `assetPattern`,
   - podstawia konkretne `version`, `fileName`, `downloadUrl` (bezpośredni link `.../releases/download/<tag>/<asset>`) oraz wyliczony `sha256`,
   - zapisuje kompletne wpisy **inline** do `standalone-games.json` (oraz opcjonalnego aliasu `quest-games.json`).
4. Dzięki temu aplikacja na goglach Meta Quest pobiera całą bibliotekę w **1 żądaniu HTTP** i od razu dysponuje zweryfikowanymi sumami `sha256`.

### Tryb drugorzędny: federowany `manifestUrl` oraz pojedynczy manifest

- Wpis w katalogu może zamiast pełnych danych podać `"manifestUrl": "https://raw.githubusercontent.com/..."`.
  - Aplikacja dociąga zewnętrzne manifesty równolegle z twardym limitem **maksymalnie 4 jednoczesnych żądań HTTP** i niezależnym lokalnym cache (`manifest_cache/<id>.json`).
  - Jeśli jedno repozytorium moda chwilowo nie odpowiada, aplikacja korzysta z jego cache bez blokowania pozostałych gier.
- Użytkownik może też wkleić w Ustawieniach link bezpośrednio do pojedynczego pliku `librehaptics-mod.json` (obiekt z polem `"id"` bez tablicy `"games"`) — parser automatycznie opakuje go jako 1-pozycyjną listę.
- Zachowana jest pełna kompatybilność wsteczna ze starszymi katalogami **Schema v1** (`downloadUrl` + `packageFileName`) oraz **Schema v2** (`artifacts[]` + `targetPathTemplate`).

---

## 2. Rozdział platformowy: `targets.standalone` vs `targets.pcvr` / `targets.pc`

Jeden manifest moda może opisywać jednocześnie wersję **Meta Quest Standalone** i **PCVR / PC**:

- Pole **`categories`** (np. `["standalone"]`, `["standalone", "pcvr"]`, `["pcvr"]`) określa obsługiwane platformy.
- Obiekt **`targets`** wydziela sekcje platformowe:
  - **`targets.standalone`**: czytane przez **LibreHaptics Player Lite (Quest)** — zawiera `androidPackageName`, `launchAfterInstall`, `requiredGameDataPaths`, `detection`, `install`, `uninstall`.
  - **`targets.pcvr`** i **`targets.pc`**: parsowane bez błędu i **bezpiecznie ignorowane na Quest** (przeznaczone dla przyszłego klienta PC).
- **Filtrowanie na Quest:** wpisy zawierające wyłącznie `targets.pcvr` / `targets.pc` (bez `targets.standalone` i bez płaskich pól standalone na poziomie root) są automatycznie pomijane na liście gier w goglach.
- **Fallback na root:** jeśli obiekt `targets.standalone` nie istnieje, aplikacja używa płaskich pól na głównym poziomie obiektu gry (`androidPackageName`, `launchAfterInstall`, `detection`, `install`, `artifacts`, `uninstall`).

---

## 3. Referencja pól JSON (`Schema v3`)

### 3.1. Koperta katalogu (`standalone-games.json` / `quest-games.json`)

| Pole | Typ | Wymagane | Opis |
|---|---|---|---|
| `schemaVersion` | `int` | Zalecane (`3`) | Wersja schematu (`1`, `2` lub `3`). |
| `games` | `GameEntry[]` | Tak (dla katalogu) | Lista wpisów gier/modów. |

### 3.2. Wpis gry / manifest moda (`GameEntry` / `librehaptics-mod.json`)

| Pole | Typ | Wymagane | Domyślne | Opis |
|---|---|---|---|---|
| `schemaVersion` | `int` | Opcjonalne | `3` | Wersja schematu dla samodzielnego pliku manifestu. |
| `id` | `string` | **Tak** | — | Unikalny identyfikator (np. `"standalone-Lambda1VR"`, `"mod-questcraft"`). |
| `name` | `string` | **Tak** | — | Nazwa wyświetlana na liście gier. |
| `version` | `string` | **Tak** | `"1.0.0"` | Aktualna wersja wydania w formacie SemVer 2.0 (np. `"1.7.4"`, `"1.1.0"`). |
| `author` | `string` | Zalecane | `"Community"` | Autor / zespół moda. |
| `description` | `string` | Zalecane | `""` | Krótki opis funkcji haptycznych widoczny po rozwinięciu karty. |
| `protocols` | `string[]` | Zalecane | `["LH Native"]` | Obsługiwane protokoły (np. `["LH Native", "TrueGear", "bHaptics"]`). |
| `categories` | `string[]` | Zalecane | `[]` | Kategorie platformowe: `"standalone"`, `"pcvr"`, `"pc"`. |
| `manifestUrl` | `string` | Opcjonalne | `""` | Link do zewnętrznego `librehaptics-mod.json` (tryb drugorzędny, max 4 równoległe pobrania). |
| `targets` | `object` | Zalecane w v3 | `null` | Obiekt z kluczami `standalone`, `pcvr`, `pc`. |
| `androidPackageName` | `string` | Opcjonalne | `""` | Fallback pakietu Android (gdy nie podano w `targets.standalone.androidPackageName`). |
| `launchAfterInstall` | `bool` | Opcjonalne | `false` | Fallback auto-uruchomienia gry po instalacji APK. |
| `requiredGameDataPaths` | `string[]` | Opcjonalne | `[]` | Lista ścieżek wymaganych danych oryginalnej gry (np. `["/sdcard/xash/valve", "/sdcard/xash/cstrike"]`). Jeśli gra jest zainstalowana, ale brakuje którejkolwiek ścieżki, Player Lite wyświetla żółte ostrzeżenie na karcie gry w bibliotece (obsługiwane zarówno w `targets.standalone`, jak i na poziomie root). |
| `detection` | `object` | Opcjonalne | *(auto)* | Fallback sekcji `detection` na poziomie root. |
| `install` | `object` | Opcjonalne | *(auto)* | Fallback sekcji `install` (`steps[]`) na poziomie root. |
| `uninstall` | `object` | Opcjonalne | *(auto)* | Fallback sekcji `uninstall` na poziomie root. |

### 3.3. Sekcja `detection` (wykrywanie instalacji i wersji)

Jeśli sekcja `detection` zostanie pominięta, aplikacja sama wygeneruje reguły na podstawie kroków z `install.steps`.

| Pole | Typ | Domyślne | Opis |
|---|---|---|---|
| `matchMode` | `"any" \| "all"` | `"any"` | `"any"` = wystarczy spełnienie dowolnej reguły; `"all"` = muszą być spełnione wszystkie. |
| `versionSource` | `"auto" \| "meta" \| "apk" \| "file_name" \| "version_file"` | `"auto"` | Preferowane źródło numeru zainstalowanej wersji. |
| `rules` | `DetectionRule[]` | *(syntetyczne)* | Lista reguł sprawdzanych przez aplikację. |

**Typy reguł w `detection.rules[]`:**

| `type` | Używane pola | Działanie |
|---|---|---|
| `"apk"` | `packageName` (opcjonalne — domyślnie `androidPackageName`) | Sprawdza obecność pakietu w Android `PackageManager` i odczytuje `versionName`. |
| `"directory"` | `path`, `safRelativeSubPath`, `requiredFiles[]` | Sprawdza istnienie folderu (bezpośrednio `/sdcard/...` lub przez SAF) oraz opcjonalnie obecność każdego pliku/podfolderu z `requiredFiles`. |
| `"file"` | `path`, `fileName`, `safRelativeSubPath`, `versionRegex` | Sprawdza konkretny plik; opcjonalnie wyciąga wersję z nazwy pliku przez `versionRegex` (grupa przechwytująca `1`). |
| `"file_prefix"` | `path`, `prefix`, `extension`, `safRelativeSubPath`, `versionRegex` | Skanuje katalog bezpośredni lub SAF w poszukiwaniu plików zaczynających się od `prefix` (z opcjonalnym rozszerzeniem, np. `".jar"`). Gdy istnieje wiele dopasowań, wybiera najwyższą wersję SemVer. |
| `"version_file"` | `path`, `fileName`, `safRelativeSubPath`, `jsonProperty` | Odczytuje wersję z pliku tekstowego (pierwsza linia, np. `.lh_mod_<id>.version`) lub pliku JSON (np. `mod.json` z `"jsonProperty": "version"` albo `"meta.version"`). |
| `"lhfxpack"` | `fileName` | Sprawdza obecność paczki `.lhfxpack` w lokalnym katalogu paczek Playera Lite. |

### 3.4. Sekcja `install.steps[]` (instalacja / reinstalacja / aktualizacja)

*(Alias zgodności ze Schema v2: `artifacts[]` oraz `targetPathTemplate` jako alias dla `targetPath`).*

| Pole | Typ | Domyślne | Opis |
|---|---|---|---|
| `kind` | `"apk" \| "mod_file" \| "mod_zip" \| "lhfxpack"` | `"lhfxpack"` | Rodzaj kroku instalacyjnego. |
| `fileName` | `string` | **Tak** | Docelowa nazwa pliku (np. `"Lambda1VR-LibreHaptics-arm64.apk"`). |
| `downloadUrl` | `string` | Wymagane w gotowym katalogu | Bezpośredni adres pobierania z **GitHub Releases** (pusty tylko w szablonie przed uruchomieniem generatora `LibreHaptics-Catalog`). |
| `assetPattern` | `string` | `""` | **Dla generatora `LibreHaptics-Catalog`**: wzorzec glob dopasowujący załącznik GitHub Release (np. `"Lambda1VR-*-arm64.apk"`, `"librehaptics-questcraft-*+1.21.4.jar"`). |
| `sha256` | `string` | `""` | Oczekiwana suma SHA-256 (hex, bez rozróżniania wielkości liter). Niezgodność przerywa instalację przed podmianą plików. |
| `version` | `string` | `""` | Opcjonalna wersja kroku (jeśli różni się od głównej wersji wpisu). |
| `targetPath` | `string` | `""` | Docelowy katalog na goglach (dla `mod_file` / `mod_zip`). |
| `safRelativeSubPath` | `string` | `""` | Podfolder tworzony/wyszukiwany w wybranym przez użytkownika drzewie SAF (np. `"mods"` — bez duplikowania `mods/mods`). |
| `requiresSaf` | `bool` | `false` | Wymusza użycie selektora SAF dla chronionych ścieżek `/sdcard/Android/data/...` na Androidzie 13–14. |
| `replacePrefix` | `string` | `""` | Przed wgraniem nowego pliku usuwa starsze pliki zaczynające się od tego prefiksu (np. `"librehaptics-questcraft-"`). |
| `writeVersionMarker` | `bool` | `false` | Zapisuje lekki plik `.lh_mod_<sanitizedId>.version` w folderze docelowym (szczególnie przydatne dla `mod_zip`). |
| `autoActivate` | `bool` | `true` | Dla `lhfxpack`: czy automatycznie ustawić paczkę jako aktywny profil po instalacji. |
| `requiresUninstallOnSignatureMismatch` | `bool` | `false` | Dla `apk`: sygnalizuje konflikt podpisu z wersją z innego źródła (np. SideQuest). Przy błędzie `FailureConflict` / `INSTALL_FAILED_UPDATE_INCOMPATIBLE` aplikacja wyświetla jasną instrukcję kliknięcia **„Odinstaluj”** i uspokaja użytkownika, że ścieżki z `preservePaths` pozostaną nietknięte. |

### 3.5. Sekcja `uninstall` (odinstalowanie + ochrona `preservePaths`)

Jeśli sekcja `uninstall` zostanie pominięta, aplikacja wygeneruje ją automatycznie: `uninstallApk` będzie równe `true` **wyłącznie wtedy**, gdy manifest zawiera krok `kind: "apk"` (więc odinstalowanie moda `.jar`/`.zip` nigdy przypadkowo nie usunie bazowej gry).

| Pole | Typ | Domyślne | Opis |
|---|---|---|---|
| `uninstallApk` | `bool?` | *(auto: `true` tylko gdy jest krok `apk`)* | Czy wywołać systemowe okno odinstalowania pakietu APK (`PackageInstaller.Uninstall`). |
| `removeLocalPack` | `bool` | `true` | Czy usunąć lokalną paczkę `.lhfxpack` i wyczyścić aktywny profil. |
| `deleteTrackedFiles` | `bool` | `true` | Czy usunąć wszystkie pliki zapisane w `.meta.json` (zarówno w `/sdcard/...`, jak i w SAF `content://...`). |
| `deleteFiles` | `{ path, fileName, safRelativeSubPath }[]` | `[]` | Konkretne pliki do usunięcia (działa również dla modów wgranych ręcznie spoza Playera Lite). |
| `deletePrefixes` | `{ path, prefix, safRelativeSubPath }[]` | `[]` | Prefiksy plików do usunięcia w katalogu bezpośrednim i/lub SAF. |
| `deleteFolders` | `string[]` | `[]` | Podfoldery należące wyłącznie do moda do usunięcia rekurencyjnego (podlegają twardym regułom bezpieczeństwa!). |
| `preservePaths` | `string[]` | `[]` | **Twarda lista chroniona** (np. `["/sdcard/xash"]`). Deinstalator blokuje usunięcie samego katalogu z tej listy, dowolnego pliku wewnątrz niego oraz dowolnego katalogu nadrzędnego wobec niego. |

> **Wbudowane reguły bezpieczeństwa deinstalatora:**
> Aplikacja **zawsze** odrzuca usuwanie katalogów systemowych (`/`, `/sdcard`, `/storage/emulated/0`, `/sdcard/Android`, `/sdcard/Android/data`, `/sdcard/Android/obb`), ścieżek zawierających `..` oraz wszystkich ścieżek kolidujących z `preservePaths`.

---

## 4. Porównywanie wersji (SemVer 2.0) i stany przycisków UI

- Porównanie wykonuje `GameVersionComparer`:
  - Ignoruje wiodące `v`/`V` (`"v1.7.4"` == `"1.7.4"`).
  - Porównuje segmenty numerycznie (`"1.10.0"` > `"1.9.0"`, `"1.7"` == `"1.7.0"`).
  - Zgodnie z SemVer 2.0 ignoruje metadane po `+` (`"1.1.0+1.21.4"` > `"1.0.0+1.21.4"`) i traktuje wersje stabilne jako nowsze od pre-release (`"1.2.0"` > `"1.2.0-beta.1"`).
- **Priorytet odczytu lokalnej wersji dla `"versionSource": "auto"`:**
  1. Ważny lokalny `.meta.json` (pomijany, jeśli pliki zniknęły lub APK w systemie zostało ręcznie zaktualizowane do innej wersji),
  2. Reguła `"version_file"` (np. `.lh_mod_<id>.version` / `mod.json`),
  3. Reguła `"file_prefix"` / `"file"` (`versionRegex` lub prefiks),
  4. `versionName` pakietu APK z `PackageManager` (gdy manifest ma regułę lub krok `apk`),
  5. Brak numeru wersji (wykryto sam folder) → status **Zainstalowana** (nie wywołuje fałszywej aktualizacji).
- **Mapowanie na przyciski w UI:**

| Warunek | Status | Przycisk główny | Przyciski dodatkowe |
|---|---|---|---|
| Gra / mod nie wykryty | `Nie zainstalowana` | **`Zainstaluj`** | `📁 Folder` *(dla modów)* |
| Wykryty, wersja GitHub ≤ lokalnej (lub lokalna nieznana) | `Zainstalowana` / `Aktywna` | **`Reinstaluj`** | **`Odinstaluj`**, `▶ Uruchom` *(gdy jest APK)*, `Aktywuj` *(gdy nieaktywny `.lhfxpack`)* |
| Wykryty, wersja GitHub **>** lokalnej (`SemVer`) | `Aktualizacja vX.Y.Z` | **`Aktualizuj do vX.Y.Z`** *(bursztynowy)* | **`Odinstaluj`**, `▶ Uruchom`, `Aktywuj` |

---

## 5. Gotowe szablony JSON (copy-paste)

### 5.1. Szablon w repo moda: `standalone-Lambda1VR/librehaptics-mod.json` (APK + `/sdcard/xash`)

Plik umieszczany w repozytorium **`standalone-Lambda1VR`** jako szablon wejściowy dla generatora `LibreHaptics-Catalog`:

```json
{
  "schemaVersion": 3,
  "id": "standalone-Lambda1VR",
  "name": "Lambda1VR (Half-Life VR)",
  "version": "1.7.4",
  "author": "LibreHaptics / DrBeef Community",
  "description": "Zmodyfikowany silnik Xash3D VR z natywną telemetrią LibreHaptics ABI v1.1 (kopnięcie broni, kierunkowe obrażenia, eksplozje i HEV Suit).",
  "protocols": ["LH Native"],
  "categories": ["standalone"],
  "targets": {
    "standalone": {
      "androidPackageName": "com.drbeef.lambda1vr",
      "launchAfterInstall": true,
      "detection": {
        "matchMode": "any",
        "versionSource": "auto",
        "rules": [
          {
            "type": "apk",
            "packageName": "com.drbeef.lambda1vr"
          },
          {
            "type": "directory",
            "path": "/sdcard/xash/valve",
            "requiredFiles": ["gameinfo.txt"]
          }
        ]
      },
      "install": {
        "steps": [
          {
            "kind": "apk",
            "fileName": "Lambda1VR-LibreHaptics-arm64.apk",
            "assetPattern": "Lambda1VR-*-arm64.apk",
            "downloadUrl": "",
            "sha256": "",
            "requiresUninstallOnSignatureMismatch": true
          },
          {
            "kind": "lhfxpack",
            "fileName": "standalone-Lambda1VR.lhfxpack",
            "assetPattern": "*.lhfxpack",
            "downloadUrl": "",
            "sha256": "",
            "autoActivate": true
          }
        ]
      },
      "uninstall": {
        "uninstallApk": true,
        "removeLocalPack": true,
        "deleteTrackedFiles": true,
        "preservePaths": ["/sdcard/xash"]
      }
    }
  }
}
```

### 5.2. Szablon w repo moda: `mod-questcraft/librehaptics-mod.json` (SAF `.jar` + multiplatform `standalone` + `pcvr`)

Plik umieszczany w repozytorium **`mod-questcraft`**:

```json
{
  "schemaVersion": 3,
  "id": "mod-questcraft",
  "name": "QuestCraft (Minecraft VR)",
  "version": "1.1.0",
  "author": "LibreHaptics Community",
  "description": "Natywny mod Fabric dla Minecrafta VR (1.21.4) + profil LHFX: walka wręcz, tarcza, łuk, eksplozje, pioruny, totem i bicie serca.",
  "protocols": ["LH Native", "TrueGear", "bHaptics"],
  "categories": ["standalone", "pcvr"],
  "targets": {
    "standalone": {
      "androidPackageName": "com.qcxr.qcxr",
      "launchAfterInstall": true,
      "detection": {
        "matchMode": "any",
        "versionSource": "auto",
        "rules": [
          {
            "type": "file_prefix",
            "path": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
            "safRelativeSubPath": "mods",
            "prefix": "librehaptics-questcraft-",
            "extension": ".jar",
            "versionRegex": "librehaptics-questcraft-([0-9]+\\.[0-9]+(?:\\.[0-9]+)?)"
          }
        ]
      },
      "install": {
        "steps": [
          {
            "kind": "mod_file",
            "fileName": "librehaptics-questcraft-1.1.0+1.21.4.jar",
            "assetPattern": "librehaptics-questcraft-*+1.21.4.jar",
            "downloadUrl": "",
            "sha256": "",
            "targetPath": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
            "safRelativeSubPath": "mods",
            "requiresSaf": true,
            "replacePrefix": "librehaptics-questcraft-",
            "writeVersionMarker": true
          },
          {
            "kind": "lhfxpack",
            "fileName": "mod-questcraft.lhfxpack",
            "assetPattern": "*.lhfxpack",
            "downloadUrl": "",
            "sha256": "",
            "autoActivate": true
          }
        ]
      },
      "uninstall": {
        "uninstallApk": false,
        "removeLocalPack": true,
        "deleteTrackedFiles": true,
        "deletePrefixes": [
          {
            "path": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
            "safRelativeSubPath": "mods",
            "prefix": "librehaptics-questcraft-"
          }
        ]
      }
    },
    "pcvr": {
      "note": "Ignorowane przez LibreHaptics Player Lite na Meta Quest; przeznaczone dla klienta PCVR Vivecraft."
    }
  }
}
```

### 5.3. Wygenerowany katalog centralny: `LibreHaptics-Catalog/standalone-games.json` (alias `quest-games.json`)

Wynikowy plik generowany przez CI `LibreHaptics-Catalog` z uzupełnionymi linkami **GitHub Releases** oraz `sha256` (aplikacja pobiera całość w **1 żądaniu HTTP**):

```json
{
  "schemaVersion": 3,
  "games": [
    {
      "id": "standalone-Lambda1VR",
      "name": "Lambda1VR (Half-Life VR)",
      "version": "1.7.4",
      "author": "LibreHaptics / DrBeef Community",
      "description": "Zmodyfikowany silnik Xash3D VR z natywną telemetrią LibreHaptics ABI v1.1.",
      "protocols": ["LH Native"],
      "categories": ["standalone"],
      "targets": {
        "standalone": {
          "androidPackageName": "com.drbeef.lambda1vr",
          "launchAfterInstall": true,
          "detection": {
            "matchMode": "any",
            "versionSource": "auto",
            "rules": [
              { "type": "apk", "packageName": "com.drbeef.lambda1vr" },
              { "type": "directory", "path": "/sdcard/xash/valve", "requiredFiles": ["gameinfo.txt"] }
            ]
          },
          "install": {
            "steps": [
              {
                "kind": "apk",
                "fileName": "Lambda1VR-1.7.4-arm64.apk",
                "assetPattern": "Lambda1VR-*-arm64.apk",
                "downloadUrl": "https://github.com/LibreHaptics/standalone-Lambda1VR/releases/download/v1.7.4/Lambda1VR-1.7.4-arm64.apk",
                "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "requiresUninstallOnSignatureMismatch": true
              },
              {
                "kind": "lhfxpack",
                "fileName": "standalone-Lambda1VR.lhfxpack",
                "assetPattern": "*.lhfxpack",
                "downloadUrl": "https://github.com/LibreHaptics/standalone-Lambda1VR/releases/download/v1.7.4/standalone-Lambda1VR.lhfxpack",
                "sha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
                "autoActivate": true
              }
            ]
          },
          "uninstall": {
            "uninstallApk": true,
            "removeLocalPack": true,
            "deleteTrackedFiles": true,
            "preservePaths": ["/sdcard/xash"]
          }
        }
      }
    },
    {
      "id": "mod-questcraft",
      "name": "QuestCraft (Minecraft VR)",
      "version": "1.1.0",
      "author": "LibreHaptics Community",
      "description": "Natywny mod Fabric dla Minecrafta VR (1.21.4) + profil LHFX.",
      "protocols": ["LH Native", "TrueGear", "bHaptics"],
      "categories": ["standalone", "pcvr"],
      "targets": {
        "standalone": {
          "androidPackageName": "com.qcxr.qcxr",
          "launchAfterInstall": true,
          "detection": {
            "matchMode": "any",
            "versionSource": "auto",
            "rules": [
              {
                "type": "file_prefix",
                "path": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
                "safRelativeSubPath": "mods",
                "prefix": "librehaptics-questcraft-",
                "extension": ".jar",
                "versionRegex": "librehaptics-questcraft-([0-9]+\\.[0-9]+(?:\\.[0-9]+)?)"
              }
            ]
          },
          "install": {
            "steps": [
              {
                "kind": "mod_file",
                "fileName": "librehaptics-questcraft-1.1.0+1.21.4.jar",
                "assetPattern": "librehaptics-questcraft-*+1.21.4.jar",
                "downloadUrl": "https://github.com/LibreHaptics/mod-questcraft/releases/download/v1.1.0/librehaptics-questcraft-1.1.0+1.21.4.jar",
                "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "targetPath": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
                "safRelativeSubPath": "mods",
                "requiresSaf": true,
                "replacePrefix": "librehaptics-questcraft-",
                "writeVersionMarker": true
              }
            ]
          },
          "uninstall": {
            "uninstallApk": false,
            "removeLocalPack": true,
            "deleteTrackedFiles": true,
            "deletePrefixes": [
              {
                "path": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
                "safRelativeSubPath": "mods",
                "prefix": "librehaptics-questcraft-"
              }
            ]
          }
        }
      }
    }
  ]
}
```

### 5.4. Mod paczkowy `.zip` z markerem wersji (`writeVersionMarker` + `version_file`)

```json
{
  "schemaVersion": 3,
  "id": "mod-bonelab-lemon",
  "name": "BONELAB (LemonLoader)",
  "version": "1.2.0",
  "categories": ["standalone"],
  "targets": {
    "standalone": {
      "androidPackageName": "com.StressLevelZero.BONELAB",
      "detection": {
        "matchMode": "any",
        "versionSource": "version_file",
        "rules": [
          {
            "type": "version_file",
            "path": "/sdcard/Android/data/com.StressLevelZero.BONELAB/files/Mods",
            "safRelativeSubPath": "Mods",
            "fileName": ".lh_mod_mod-bonelab-lemon.version"
          },
          {
            "type": "file",
            "path": "/sdcard/Android/data/com.StressLevelZero.BONELAB/files/Mods",
            "safRelativeSubPath": "Mods",
            "fileName": "LibreHapticsBonelab.dll"
          }
        ]
      },
      "install": {
        "steps": [
          {
            "kind": "mod_zip",
            "fileName": "bonelab-librehaptics-1.2.0.zip",
            "assetPattern": "bonelab-librehaptics-*.zip",
            "downloadUrl": "https://github.com/LibreHaptics/mod-bonelab/releases/download/v1.2.0/bonelab-librehaptics-1.2.0.zip",
            "sha256": "...",
            "targetPath": "/sdcard/Android/data/com.StressLevelZero.BONELAB/files/Mods",
            "safRelativeSubPath": "Mods",
            "requiresSaf": true,
            "writeVersionMarker": true
          }
        ]
      },
      "uninstall": {
        "uninstallApk": false,
        "deleteTrackedFiles": true,
        "deleteFiles": [
          {
            "path": "/sdcard/Android/data/com.StressLevelZero.BONELAB/files/Mods",
            "safRelativeSubPath": "Mods",
            "fileName": "LibreHapticsBonelab.dll"
          }
        ]
      }
    }
  }
}
```

### 5.5. Opcja drugorzędna: wpis federowany przez `manifestUrl`

```json
{
  "schemaVersion": 3,
  "games": [
    {
      "id": "standalone-Lambda1VR",
      "manifestUrl": "https://raw.githubusercontent.com/LibreHaptics/standalone-Lambda1VR/main/librehaptics-mod.json"
    }
  ]
}
```

### 5.6. Minimalny wpis dla czystego profilu `.lhfxpack`

```json
{
  "id": "beat_saber_quest",
  "name": "Beat Saber (Quest)",
  "version": "1.0.4",
  "categories": ["standalone"],
  "androidPackageName": "com.beatgames.beatsaber",
  "install": {
    "steps": [
      {
        "kind": "lhfxpack",
        "fileName": "beat_saber_quest.lhfxpack",
        "assetPattern": "*.lhfxpack",
        "downloadUrl": "https://github.com/LibreHaptics/LibreHaptics-Catalog/releases/download/packs-v1.0.4/beat_saber_quest.lhfxpack",
        "sha256": "..."
      }
    ]
  }
}
```

---

## 6. Checklista publikacji nowej wersji moda (GitHub Releases + `LibreHaptics-Catalog`)

1. Zbuduj artefakt (np. `Lambda1VR-1.8.0-arm64.apk` lub `librehaptics-questcraft-1.2.0+1.21.4.jar`).
2. Wylicz sumę kontrolną:
   ```bash
   sha256sum Lambda1VR-1.8.0-arm64.apk
   ```
3. Utwórz **GitHub Release** w repo moda (np. tag `v1.8.0` w `standalone-Lambda1VR`) i załącz artefakty pasujące do `assetPattern`.
4. Zaktualizuj `"version"` w `librehaptics-mod.json` (lub uruchom generator CI w `LibreHaptics-Catalog`, który wygeneruje zaktualizowany `standalone-games.json` i alias `quest-games.json` z nowymi `downloadUrl` + `sha256`).
5. W **LibreHaptics Player Lite** kliknij **`↻ GitHub`** — zainstalowana gra natychmiast przełączy przycisk na **`Aktualizuj do v1.8.0`**.
