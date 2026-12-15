# Команды интеграции Stage 3

`IAloCommands.ExecuteAsync(UiRequest, CancellationToken)` возвращает `UiResult(Success, Message, Code, DataId)`. `DataId` — стабильный локальный ID созданного/открытого объекта. `Run/Execute` показывают общий ProgressBar и InfoBar ошибок, при успехе UI читает подтверждённое состояние. Для auth есть отдельный индикатор/ошибка; для загрузок отдельный диалог с 0–100%. `DemoFailure` только для тестов. Реальный адаптер заменяет fixture ID реальными, не доверяет роли из UI, применяет серверное подтверждение к переданному `SocialState` или заменяет модель хранилищем/событиями. Входные пароли для реального адаптера нельзя журналировать, демо их не сохраняет.

| Команда | Вход UiRequest | Успех | Ошибка/отмена |
|---|---|---|---|
| SignInNickname | Text = ник | SignedIn, имя профиля, открытие чата | invalid_input, остаётся экран входа |
| SignInPassword | Text = логин, DemoPassword | Тот же локальный вход | invalid_input; настоящие auth_failed/network_error — задача адаптера |
| SignOut | без данных | экран входа, закрытие локального вызова | UI не разрешает при активном разговоре |
| CreateCommunity | Text | новый ID, default text/voice rooms, owner | duplicate/invalid_input |
| JoinCommunity | Text = код | community ID, роль member | not_found; не добавляет при ошибке |
| Invite | TargetId = сообщество | Message = код, копирование | not_found |
| UpdateCommunity | TargetId, Text | переименовать, сохранить комнаты | forbidden/duplicate/invalid_input |
| CreateChannel | TargetId, Text, Enabled=true для voice | ID нового канала | forbidden/invalid_input |
| RenameChannel | TargetId, RoomId, Text | переименование без изменения ID | forbidden/invalid_input |
| SendFriendRequest | Text = ник | ID исходящей заявки, строка ожидания | duplicate/invalid_input |
| AcceptFriend/DeclineFriend | TargetId = контакт | перенос в friends / удаление входящей | not_found |
| OpenDm | TargetId = друг | DataId = dm room, открыть историю | not_found |
| SendMessage | TargetId = room ID, Text, ReplyId?, Emoji? | DataId = message ID | invalid_input/not_found; не очищать composer при ошибке |
| React | TargetId = message ID, Text=heart | переключение реакции | not_found/invalid_input |
| DeleteMessage | TargetId = message ID | убрать своё сообщение | forbidden; UI подтверждает действие |
| SendSticker | TargetId, Sticker ID, ReplyId? | отдельное сообщение с ресурсом | invalid_input/not_found |
| UploadAttachment | TargetId, AttachmentInfo(Name, Bytes, IsPhoto, PreviewAsset), ReplyId? | прогресс, сообщение с вложением | transfer_failed/invalid_input/not_found; повторить, не добавлять при ошибке |
| DownloadAttachment | TargetId = message ID | прогресс, Downloaded=true | transfer_failed/not_found; повторить |
| Search | Text | поиск по модели, открыть room + message | invalid_input; пустой результат отдельное состояние |
| UpdateProfile | ProfileData(Name, Bio, Status, Avatar, Banner, Frame) | обновить имя и изображения | invalid_input; старый профиль сохраняется |
| StartCall/SimulateIncomingCall | TargetId = peer ID | исходящий/входящий | not_found/busy |
| AcceptCall | TargetId = peer ID | ожидание соединения, Active | invalid_state |
| DeclineCall/EndCall | TargetId = peer ID | Ended, назад к переписке | invalid_state |
| SetMicrophone/SetDeafen | Enabled, TargetId (при личном вызове) | общий флаг участника | device_lost/permission_denied |

Для реального чата: добавлять события доставки, удаления, набора, входящие запросы/звонки, подтверждённые ID комнаты/сообщения, токены сессии, реальные списки членства. Для вложений: добавить ID загрузки, источник потока, обработку отмены/паузы, прогресс из байтов, безопасный системный выбор пути и фактическую проверку результата скачивания. Для звонков: разделить отправку запроса, ringing, accept, connecting, получение аудиодорожки, reconnect и end; активное состояние подтверждать только после медиа. Не заявляется E2EE, серверное хранение и протокол не менялись. Stage 1/2 контракты голосовых функций: `Stage2.md`; в Stage 3 TargetId голосового канала — ID комнаты, не отображаемое название.
