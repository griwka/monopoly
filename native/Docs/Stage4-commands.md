# Контракты настроек для интегратора

Интерфейс остаётся `IAloCommands.ExecuteAsync(UiRequest, CancellationToken)`. `UiResult.Success`, `Message`, `Code` отражают итог. `SaveSettings` принимает `Preferences` (SettingsState), остальные операции прежних этапов сохраняют контракт. Демо-адаптер валидирует ID и значения, а запись JSON выполняет UI-слой после положительного ответа. Интегратору следует заменить тестовые ID устройств стабильными ID реальной системы и обновить правила валидации. Не пересылать локальные профили или локальные предпочтения на сервер без необходимости.

| Команда | Вход | Ожидание | Успех | Ошибки и восстановление |
|---|---|---|---|---|
| SaveSettings | Preferences: EventVolume, Sounds, Microphone, Output, MicGain, OutputVolume, NoiseSuppression, Theme, Motion, Resolution, Fps, Bitrate, ShareAudio | прогресс, блокировка сохранения | применить тему, записать JSON, следующий показ получает настройки | invalid_input, storage_error, error; диалог остаётся открытым |
| TestMicrophone | TargetId выбранного устройства; DemoFailure: permission_denied/device_lost | прогресс и имитация уровня | сообщение о проверке | permission_denied, device_lost; выбрать другой микрофон, повторить |
| TestOutput | TargetId выбранного устройства | прогресс | WAV через системный выход Windows | device_lost/error; выбрать другой выход |
| SetPeerVolume | TargetId, Volume 0–200, StreamVolume 0–200 | прежний индикатор команды | два значения записаны независимо | invalid_input/storage_error, показать сообщение |
| SetViewerVolume | TargetId, StreamId, StreamVolume 0–200 | прежний индикатор команды | обновить уровень трансляции, записать независимо от голоса | not_found/invalid_input/storage_error |
| UpdateProfile | ProfileData | прежний индикатор команды | обновить общую модель; сохранить демо-профиль | invalid_input/storage_error |
| StartShare/ChangeShare | CaptureOptions.SourceId, Resolution, Fps, BitrateMbps, IncludeAudio | диалог выбора, ожидание | новый источник/качество; при новом показе начальные значения из настроек | source_lost, permission_denied, invalid_quality; отмена сохраняет текущий показ |

Звуки: адаптер реальных входящих сообщений, упоминаний, личных сообщений, заявок и действий UI должен вызывать политику воспроизведения для соответствующего ID; полный список в `Assets/Sounds/manifest.json`. В демо `CommandSound` обслуживает команды, а `PlayEvent` — отдельные состояния. Реальные тесты оборудования и RNNoise делаются адаптером, не UI. Для настоящего сохранения профилей используйте ID аккаунта, не ник.
