# Контракт интеграции, этап 1

Интерфейс `IAloCommands.ExecuteAsync(UiRequest, CancellationToken)` и `UiResult(Success, Message, Code)` в `Alo.Client/Services/Commands.cs`. Локальные fixture ID (`self`, `artem`, `monitor-2` и т.д.) при интеграции заменить действующими идентификаторами. Команды пока возвращают локальный ответ, а UI меняется после подтверждения. `Run` блокирует повторную команду до результата, но не показывает универсальный индикатор ожидания — это дополняется на следующем этапе. Подключение/смена показа использует временный диалоговый выбор и применяет результат только при успехе.

| UiAction | Вход | Успех / локальный результат | Возможные ошибки при интеграции |
|---|---|---|---|
| JoinVoice, LeaveVoice | TargetId (канал) | Подключить/отключить панель | not_found, forbidden, disconnected |
| SetMicrophone | Enabled (true = микрофон включён) | Обновить флаг, строку, карточку и обе кнопки | permission_denied, device_lost |
| SetDeafen | Enabled (true = звук отключён) | Независимый флаг и иконки | device_lost |
| SetPeerVolume | TargetId (участник), Volume, StreamVolume (0–200%) | Сохранить два локальных уровня | peer_not_found, invalid_input |
| SendMessage | TargetId (канал), Text | Добавить сообщение | invalid_input, forbidden, disconnected |
| StartShare, ChangeShare | Capture(SourceId, Resolution, Fps, IncludeAudio, BitrateMbps) | Превью, подпись, статус показа; при отмене смены старый источник остаётся | invalid_source, source_lost, permission_denied, invalid_quality, media_failed |
| StopShare | текущий сеанс | Убрать превью, остаться в голосе | already_stopped, media_failed |
| WatchShare, StopWatching | TargetId (участник в демо; позднее также streamId) | Показать/скрыть условное видео | source_lost, ended, disconnected |
| CreateCommunity | Text (название) | Изменить имя локального сообщества, открыть # общий | invalid_input, duplicate, disconnected |
| Invite, Settings, OpenProfile, Search | Резерв в enum | Часть операций локальные, без адаптера | Подключить при интеграции |

Доступ к устройствам, соединение и поток медиа в этой поставке не выполняются. В SourcePicker отказ доступа и исчезновение источника симулируются отдельными чекбоксами до вызова адаптера. На следующих этапах перенести эти состояния в структурированные UiResult и предусмотреть повторный выбор микрофона. Для реального просмотра необходимо дождаться медиадорожки, а не только успешного ответа на команду. Все дальнейшие операции (auth, приглашение/права, заявки, личные вызовы, файлы и прогресс, сохранение настроек, устройства, RNNoise, запись, camera, качество, уведомления) требуют расширения интерфейса и UI. Статусы из документа заказчика не проверялись по серверу.

**Дополнение этапа 2:** актуальное расширение контракта, StreamId, DemoFailure, запись, громкость зрителя и reconnect см. `Stage2.md`. Старое описание отражает состояние первой передачи.
