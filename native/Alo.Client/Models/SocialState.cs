using Alo.Client.Services;
namespace Alo.Client.Models;

public sealed record ChatRoom(string Id, string Name, bool Voice = false);
public sealed class Community(string id, string name, bool owner, string invite, IEnumerable<ChatRoom>? rooms = null)
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public bool Owner { get; } = owner;
    public string InviteCode { get; } = invite;
    public List<ChatRoom> Rooms { get; } = rooms?.ToList()
        ?? [new(id+"-general", "общий"), new(id+"-voice", "Игровая", true)];
}
public sealed record Contact(string Id, string Name, bool Online = true);
public sealed record AttachmentInfo(string Name, long Bytes, bool IsPhoto = false, string? PreviewAsset = null);
public sealed record ChatMessage(string Id, string RoomId, string AuthorId, string Who, string Text, string Time,
    string? ReplyTo = null, AttachmentInfo? Attachment = null, string? Emoji = null, string? Sticker = null)
{
    public ConversationKey? Conversation { get; init; }
    public string? Reaction { get; set; }
    public bool Downloaded { get; set; }
}
public sealed record ProfileData(string Name, string Bio, string Status, string Avatar, string Banner, string Frame);
public enum CallPhase { None, Incoming, Outgoing, Connecting, Active, Ended }
public sealed record DirectCall(string PeerId, CallPhase Phase);

// State belongs to the local adapter; the integration layer will hydrate it from real results/events.
public sealed class SocialState
{
    public const string Self = "self";
    public bool SignedIn { get; private set; }
    public ProfileData Profile { get; private set; } = new("Griwka", "На связи", "В сети", "classic", "ember-orbit", "none");
    public List<Community> Communities { get; } = [];
    public List<Contact> Friends { get; } = [];
    public List<Contact> Incoming { get; } = [];
    public List<Contact> Outgoing { get; } = [];
    public List<ChatMessage> Messages { get; } = [];
    public DirectCall? Call { get; private set; }
    public SocialState(bool seedDemoData = true)
    {
        if (!seedDemoData) return;
        Friends.AddRange([new("artem", "artem"), new("mira", "Mira")]);
        Incoming.Add(new("nika", "Nika"));
        var c = new Community("monopoliya", "Monopoliya", true, "ALO-DEMO");
        c.Rooms.AddRange([new("monopoliya-media","медиа"),new("monopoliya-ideas","идеи"),new("monopoliya-business","бизнес",true),new("monopoliya-lounge","Лаунж",true)]);
        Communities.Add(c);
        var channel = new ConversationKey(ConversationKind.Channel, "monopoliya-general", c.Id);
        var direct = new ConversationKey(ConversationKind.Direct, "artem");
        Messages.AddRange([
            new("seed-1","monopoliya-general","artem","artem","Всем привет! Добро пожаловать в Alo.","18:17") { Conversation = channel },
            new("seed-2","monopoliya-general",Self,"Griwka","Ало, приём! Проверяем связь 🔥","18:18") { Conversation = channel },
            new("seed-3","monopoliya-general","mira","Mira","Закинула дизайн для нового интерфейса.","18:20",Attachment:new("Alo-design.pdf",2400000)) { Conversation = channel },
            new("seed-dm","dm:artem","artem","artem","Привет! Сегодня в голос?","18:10") { Conversation = direct }]);
    }
    public static readonly string[] EmojiIds = ["afk","angry","confused","cool","cry","facepalm","happy","hear","hype","laugh","love","mute","no","ok","party","sad","shush","sick","sleep","stream","surprise","think","wait","wink"];
    public static readonly string[] StickerIds = ["be-right-back","dm","gg","good-night","hello","join-voice","lag","live","mic-broken","nice","not-heard","thanks"];
    public static readonly string[] AvatarIds = ["artist","astronaut","book","bot","classic","detective","dj","explorer","gamer","headphones","night","pilot","sleep","sun","wizard"];
    public static readonly string[] BannerIds = (from color in new[]{"coral","ember","glacier","lunar","moss","orchid"} from shape in new[]{"dunes","glass","night","orbit","signal"} select color+"-"+shape).ToArray();
    public static readonly string[] FrameIds = ["none","circuit","comet","crown","halo","leaves","orbit","petals","pixel","prism","wave"];
    public static readonly string[] StatusIds = ["В сети","Отошёл","Не беспокоить","Не в сети"];
    public static string Dm(string peer) => "dm:" + peer;
    public string DisplayName(string id) => id == Self ? Profile.Name : Friends.Concat(Incoming).Concat(Outgoing).FirstOrDefault(x=>x.Id==id)?.Name ?? id;
    public bool HasRoom(string? room) => room != null && (Communities.Any(c=>c.Rooms.Any(r=>r.Id==room&&!r.Voice)) || Friends.Any(f=>Dm(f.Id)==room));
    internal ConversationKey? ResolveConversation(string room)
    {
        var matches = Communities
            .Where(community => community.Rooms.Any(channel => channel.Id == room && !channel.Voice))
            .Select(community => new ConversationKey(ConversationKind.Channel, room, community.Id))
            .Concat(Friends.Where(friend => Dm(friend.Id) == room)
                .Select(friend => new ConversationKey(ConversationKind.Direct, friend.Id)))
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    public IEnumerable<ChatMessage> History(string room) => Messages.Where(m=>m.RoomId==room);
    public IEnumerable<ChatMessage> Search(string query) => Messages.Where(m=>m.Text.Contains(query,StringComparison.OrdinalIgnoreCase)||DisplayName(m.AuthorId).Contains(query,StringComparison.OrdinalIgnoreCase)||m.Attachment?.Name.Contains(query,StringComparison.OrdinalIgnoreCase)==true);
    public string RoomTitle(string id) => id.StartsWith("dm:") ? DisplayName(id[3..]) : Communities.SelectMany(c=>c.Rooms).FirstOrDefault(r=>r.Id==id)?.Name ?? id;
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static bool ValidName(string? n, int max=48) => !string.IsNullOrWhiteSpace(n) && n.Trim().Length<=max;
    public (bool Ok,string Message,string Code,string? Id) Apply(UiRequest r)
    {
        (bool,string,string,string?) Ok(string msg="Готово (демо)",string? id=null)=>(true,msg,"ok",id);
        (bool,string,string,string?) Fail(string msg,string code="invalid_input")=>(false,msg,code,null);
        if(!SignedIn && r.Action is not (UiAction.SignInNickname or UiAction.SignInPassword))return Fail("Сначала войдите в Alo.","unauthorized");
        var text=r.Text?.Trim()??"";
        var c=Communities.FirstOrDefault(x=>x.Id==r.TargetId);
        var m=Messages.FirstOrDefault(x=>x.Id==r.TargetId);
        var friend=Friends.FirstOrDefault(x=>x.Id==r.TargetId);
        switch(r.Action)
        {
            case UiAction.SignInNickname:
            case UiAction.SignInPassword:
                if(!ValidName(text,32))return Fail("Введите ник от 1 до 32 символов.");
                if(r.Action==UiAction.SignInPassword&&string.IsNullOrWhiteSpace(r.DemoPassword))return Fail("Введите пароль. В демо он не проверяется сервером.");
                Profile=Profile with {Name=text}; SignedIn=true; return Ok("Вы вошли в Alo (демо).");
            case UiAction.SignOut: SignedIn=false;Call=null;return Ok();
            case UiAction.CreateCommunity:
                if(!ValidName(text))return Fail("Введите название до 48 символов.");
                if(Communities.Any(x=>x.Name.Equals(text,StringComparison.OrdinalIgnoreCase)))return Fail("Сообщество с таким названием уже есть.","duplicate");
                var created=new Community(NewId(),text,true,"ALO-"+NewId()[..6].ToUpperInvariant()); Communities.Add(created);return Ok("Сообщество создано.",created.Id);
            case UiAction.JoinCommunity:
                var existing=Communities.FirstOrDefault(x=>x.InviteCode.Equals(text,StringComparison.OrdinalIgnoreCase));
                if(existing!=null)return Ok("Вы уже состоите в сообществе.",existing.Id);
                if(!text.Equals("ALO-GUEST",StringComparison.OrdinalIgnoreCase))return Fail("Код не найден. Для демо используйте ALO-GUEST.","not_found");
                var guest=new Community("guest","Alo Lounge",false,"ALO-GUEST");Communities.Add(guest);return Ok("Вы вступили в сообщество.",guest.Id);
            case UiAction.Invite:
                if(c==null)return Fail("Сообщество не найдено.","not_found");return Ok(c.InviteCode,c.Id);
            case UiAction.UpdateCommunity:
                if(c?.Owner!=true)return Fail("Изменять сообщество может только владелец.","forbidden");
                if(!ValidName(text))return Fail("Введите название до 48 символов.");
                if(Communities.Any(x=>x!=c&&x.Name.Equals(text,StringComparison.OrdinalIgnoreCase)))return Fail("Название уже занято.","duplicate");
                c.Name=text;return Ok();
            case UiAction.CreateChannel:
                if(c?.Owner!=true)return Fail("Создавать каналы может только владелец.","forbidden");
                if(!ValidName(text)||c.Rooms.Any(x=>x.Name.Equals(text,StringComparison.OrdinalIgnoreCase)&&x.Voice==(r.Enabled==true)))return Fail("Введите уникальное название канала до 48 символов.");
                var room=new ChatRoom(NewId(),text,r.Enabled==true);c.Rooms.Add(room);return Ok("Канал создан.",room.Id);
            case UiAction.RenameChannel:
                if(c?.Owner!=true)return Fail("Недостаточно прав.","forbidden");
                var old=c.Rooms.FirstOrDefault(x=>x.Id==r.RoomId);if(old==null||!ValidName(text)||c.Rooms.Any(x=>x.Id!=old.Id&&x.Voice==old.Voice&&x.Name.Equals(text,StringComparison.OrdinalIgnoreCase)))return Fail("Название не подходит.");
                c.Rooms[c.Rooms.IndexOf(old)]=old with {Name=text};return Ok();
            case UiAction.SendFriendRequest:
                if(!ValidName(text,32)||text.Equals(Profile.Name,StringComparison.OrdinalIgnoreCase))return Fail("Введите ник другого пользователя.");
                if(Friends.Concat(Outgoing).Concat(Incoming).Any(x=>x.Name.Equals(text,StringComparison.OrdinalIgnoreCase)))return Fail("Пользователь уже в списке или заявка существует.","duplicate");
                var contact=new Contact(NewId(),text,false);Outgoing.Add(contact);return Ok("Заявка отправлена (демо).",contact.Id);
            case UiAction.AcceptFriend:
            case UiAction.DeclineFriend:
                var incoming=Incoming.FirstOrDefault(x=>x.Id==r.TargetId);if(incoming==null)return Fail("Заявка больше недоступна.","not_found");
                Incoming.Remove(incoming);if(r.Action==UiAction.AcceptFriend)Friends.Add(incoming);return Ok();
            case UiAction.OpenDm:
                return friend==null?Fail("Пользователь не в списке друзей.","not_found"):Ok(id:Dm(friend.Id));
            case UiAction.SendMessage:
            case UiAction.UploadAttachment:
            case UiAction.SendSticker:
                if(!HasRoom(r.TargetId))return Fail("Чат не найден.","not_found");
                if(r.Action==UiAction.SendMessage&&text.Length==0&&r.Emoji==null)return Fail("Введите сообщение.");
                if(text.Length>4000)return Fail("Сообщение слишком длинное.");
                if(r.ReplyId!=null&&!Messages.Any(x=>x.Id==r.ReplyId&&x.RoomId==r.TargetId))return Fail("Исходное сообщение недоступно.","not_found");
                if(r.Action==UiAction.UploadAttachment&&(r.Attachment==null||r.Attachment.Bytes<=0||string.IsNullOrWhiteSpace(r.Attachment.Name)))return Fail("Выберите файл.");
                if(r.Emoji!=null&&!EmojiIds.Contains(r.Emoji))return Fail("Эмодзи недоступен.");
                if(r.Action==UiAction.SendSticker&&(r.Sticker==null||!StickerIds.Contains(r.Sticker)))return Fail("Выберите стикер.");
                var message=new ChatMessage(NewId(),r.TargetId!,Self,Profile.Name,text,DateTime.Now.ToString("HH:mm"),r.ReplyId,r.Attachment,r.Emoji,r.Sticker)
                {
                    Conversation = ResolveConversation(r.TargetId!)
                };
                Messages.Add(message);return Ok(id:message.Id);
            case UiAction.React:
                if(m==null)return Fail("Сообщение удалено.","not_found");if(text!="heart")return Fail("Реакция недоступна.");m.Reaction=m.Reaction==text?null:text;return Ok();
            case UiAction.DeleteMessage:
                if(m?.AuthorId!=Self)return Fail("Можно удалить только своё сообщение.","forbidden");Messages.Remove(m);return Ok();
            case UiAction.DownloadAttachment:
                if(m?.Attachment==null)return Fail("Вложение недоступно.","not_found");m.Downloaded=true;return Ok("Загрузка завершена (демо, файл не сохранён на диск).");
            case UiAction.Search:
                return text.Length==0?Fail("Введите запрос."):Ok();
            case UiAction.UpdateProfile:
                if(r.Profile==null||!ValidName(r.Profile.Name,32)||r.Profile.Bio.Length>160)return Fail("Ник до 32 символов, описание до 160.");
                if(!AvatarIds.Contains(r.Profile.Avatar)||!BannerIds.Contains(r.Profile.Banner)||!FrameIds.Contains(r.Profile.Frame)||!StatusIds.Contains(r.Profile.Status))return Fail("Вариант оформления недоступен.");Profile=r.Profile with {Name=r.Profile.Name.Trim()};return Ok();
            case UiAction.StartCall:
            case UiAction.SimulateIncomingCall:
                if(friend==null)return Fail("Собеседник не найден.","not_found");if(Call!=null&&Call.Phase!=CallPhase.Ended)return Fail("Другой вызов уже активен.","busy");
                Call=new(friend.Id,r.Action==UiAction.StartCall?CallPhase.Outgoing:CallPhase.Incoming);return Ok();
            case UiAction.AcceptCall:
                if(Call==null||Call.PeerId!=r.TargetId||Call.Phase is not (CallPhase.Incoming or CallPhase.Outgoing))return Fail("Нет ожидающего вызова.","invalid_state");Call=Call with {Phase=CallPhase.Active};return Ok();
            case UiAction.DeclineCall:
            case UiAction.EndCall:
                if(Call==null||Call.PeerId!=r.TargetId||Call.Phase==CallPhase.Ended)return Fail("Нет активного вызова.","invalid_state");Call=Call with {Phase=CallPhase.Ended};return Ok();
            default:return Ok();
        }
    }
}
