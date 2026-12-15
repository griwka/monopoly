// Translate scoped UI commands to the existing Python API under the session gate.
using System.Net;
using System.Text;
using System.Text.Json;
using Alo.Client.Models;
namespace Alo.Client.Services;
internal sealed partial class OnlineBackend
{
    private enum SocialResponse { Ack, Id, Invite, Search, Context }
    private sealed record SocialCall(string Action, object Body, SocialResponse Response = SocialResponse.Ack,
        bool Mutation = true, string? Space = null, ConversationKey? Conversation = null);
    private static string RequiredText(string? value, int limit)
    {
        var text = value?.Trim();
        // Count Unicode scalar values to match Python's length check.
        if (string.IsNullOrEmpty(text) || text.EnumerateRunes().Count() > limit) throw new ArgumentException("Некорректный текст.");
        return text;
    }
    private static ConversationKey CheckKey(ConversationKey key)
    {
        _ = PositiveId(key.Id);
        if (key.Kind == ConversationKind.Channel) _ = PositiveId(key.SpaceId);
        else if (key.Kind != ConversationKind.Direct || key.SpaceId != null) throw new ArgumentException("Переписка.");
        return key;
    }
    private static ConversationKey SendKey(UiRequest r)
    {
        if (r.Message != null) throw new ArgumentException("Неожиданный ключ сообщения.");
        if (r.Conversation is { } key)
        {
            if (r.TargetId != null || r.RoomId != null || r.ReplyId != null) throw new ArgumentException("Смешанные ключи.");
            return CheckKey(key);
        }
        // Strict compatibility with M03 only. New MainWindow must never use this path.
        if (r.Action != UiAction.SendMessage || r.Reply != null || r.Emoji != null || r.Sticker != null) throw new ArgumentException("Нужен ключ переписки.");
        return CheckKey(r.RoomId == null
            ? new(ConversationKind.Direct,r.TargetId!) : new(ConversationKind.Channel,r.RoomId,r.TargetId));
    }
    private static MessageKey TargetMessage(UiRequest r)
    {
        if (r.Message is not { } m || r.TargetId != null || r.RoomId != null || r.ReplyId != null || r.Reply != null)
            throw new ArgumentException("Нужен ключ сообщения.");
        _ = CheckKey(m.Conversation); _ = PositiveId(m.Id);
        if (r.Conversation is { } c && c != m.Conversation) throw new ArgumentException("Разные переписки.");
        return m;
    }
    private static string MessageBody(UiRequest r)
    {
        if (r.Attachment != null) throw new NotSupportedException();
        if (r.Action == UiAction.SendSticker)
        {
            if (r.Emoji != null || !string.IsNullOrWhiteSpace(r.Text) || r.Sticker == null ||
                !SocialState.StickerIds.Contains(r.Sticker,StringComparer.Ordinal)) throw new ArgumentException("Стикер.");
            return $":stickers/{r.Sticker}:";
        }
        if (r.Sticker != null) throw new ArgumentException("Стикер.");
        if (r.Emoji != null)
        {
            if (!string.IsNullOrWhiteSpace(r.Text) || !SocialState.EmojiIds.Contains(r.Emoji,StringComparer.Ordinal))
                throw new ArgumentException("Эмодзи отправляется отдельно.");
            return $":emoji/{r.Emoji}:";
        }
        return RequiredText(r.Text,2000);
    }
    private static SocialCall BuildSocialCall(UiRequest r)
    {
        switch (r.Action)
        {
            case UiAction.UpdateProfile:
            {
                if (r.Profile != null || r.StyleEdit != null || r.AccountEdit is not { } draft)
                    throw new ArgumentException("Нужен сетевой профиль.");
                var edit = OnlineProfileRules.Normalize(draft);
                return new("account", new { name = edit.Name, bio = edit.Bio, status = edit.Status, @private = edit.Private });
            }
            case UiAction.UpdateProfileStyle:
            {
                if (r.Profile != null || r.AccountEdit != null || r.StyleEdit is not { } draft)
                    throw new ArgumentException("Нужно сетевое оформление.");
                var edit = OnlineProfileRules.Validate(draft);
                return new("profile", new { avatar = edit.Avatar, frame = edit.Frame });
            }
            case UiAction.CreateCommunity: return new("create",new {name=RequiredText(r.Text,50)},SocialResponse.Id);
            case UiAction.JoinCommunity: return new("join",new {invite=RequiredText(r.Text,80)},SocialResponse.Id);
            case UiAction.UpdateCommunity: return new("rename_space",new {sid=PositiveId(r.TargetId),name=RequiredText(r.Text,50)});
            case UiAction.CreateChannel:
                return new("room",new {sid=PositiveId(r.TargetId),name=RequiredText(r.Text,50),kind=r.Enabled switch
                    {true=>"voice",false=>"text",_=>throw new ArgumentException("Тип канала.")}});
            case UiAction.RenameChannel: return new("rename_room",new {sid=PositiveId(r.TargetId),rid=PositiveId(r.RoomId),name=RequiredText(r.Text,50)});
            case UiAction.Invite: return new("invite",new {sid=PositiveId(r.TargetId)},SocialResponse.Invite,false);
            case UiAction.RotateInvite: return new("rotate_invite",new {sid=PositiveId(r.TargetId)});
            case UiAction.SendFriendRequest: case UiAction.AcceptFriend: return new("friend",new {peer=PositiveId(r.TargetId)});
            case UiAction.DeclineFriend: case UiAction.CancelFriendRequest: case UiAction.RemoveFriend:
                return new("unfriend",new {peer=PositiveId(r.TargetId)});
            case UiAction.SendMessage: case UiAction.SendSticker:
            {
                var c=SendKey(r); var text=MessageBody(r);
                if (r.Reply is { } parent && parent.Conversation != c) throw new ArgumentException("Ответ другой переписке.");
                long? reply=r.Reply is { } p ? PositiveId(p.Id) : r.ReplyId != null ? PositiveId(r.ReplyId) : null;
                return c.Kind == ConversationKind.Channel
                    ? new("send",new {sid=PositiveId(c.SpaceId),rid=PositiveId(c.Id),text,reply})
                    : new("direct_send",new {peer=PositiveId(c.Id),text,reply});
            }
            case UiAction.React: case UiAction.DeleteMessage: case UiAction.ReadSearchContext:
            {
                var m=TargetMessage(r); var c=m.Conversation; var mid=PositiveId(m.Id);
                if (r.Action == UiAction.React)
                {
                    var on=r.Enabled ?? throw new ArgumentException("Состояние реакции.");
                    return c.Kind == ConversationKind.Channel
                        ? new("react",new {sid=PositiveId(c.SpaceId),rid=PositiveId(c.Id),mid,on})
                        : new("direct_react",new {peer=PositiveId(c.Id),mid,on});
                }
                if (c.Kind != ConversationKind.Channel) throw new NotSupportedException();
                return r.Action == UiAction.DeleteMessage
                    ? new("delete_message",new {sid=PositiveId(c.SpaceId),rid=PositiveId(c.Id),mid})
                    : new("around",new {sid=PositiveId(c.SpaceId),rid=PositiveId(c.Id),mid},SocialResponse.Context,false,Conversation:c);
            }
            case UiAction.Search: return new("search",new {sid=PositiveId(r.TargetId),query=RequiredText(r.Text,160)},SocialResponse.Search,false,Space:r.TargetId);
            case UiAction.Typing:
            {
                if (r.TargetId != null || r.RoomId != null || r.ReplyId != null || r.Message != null || r.Reply != null)
                    throw new ArgumentException("Смешанные ключи.");
                var c=CheckKey(r.Conversation ?? throw new ArgumentException("Канал."));
                if (c.Kind != ConversationKind.Channel) throw new NotSupportedException();
                return new("typing",new {sid=PositiveId(c.SpaceId),rid=PositiveId(c.Id)},Mutation:false);
            }
            default: throw new NotSupportedException();
        }
    }
    public async Task<UiResult> ExecuteAsync(UiRequest request,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SocialCall route;
        try { route=BuildSocialCall(request); }
        catch (ArgumentException) { return new(false,"Проверьте параметры.","invalid_input"); }
        catch (NotSupportedException) { return new(false,"Операция пока не поддерживается.","not_supported"); }
        bool dispatched=false;
        try
        {
            return await gate.RunAsync(async ct =>
            {
                var result=await Call(route.Action,route.Body,ct,()=>dispatched=true).ConfigureAwait(false);
                switch(route.Response)
                {
                    case SocialResponse.Id: return new UiResult(true,"Готово.",DataId:ApiProjection.ReadId(result,"id"));
                    case SocialResponse.Invite: return new UiResult(true,"Код получен.",InviteCode:ApiProjection.ReadInvite(result));
                    case SocialResponse.Search: return new UiResult(true,"Поиск завершён.",SearchHits:ApiProjection.ReadSearch(route.Space!,result));
                    case SocialResponse.Context: return new UiResult(true,"Контекст загружен.",SearchContext:ApiProjection.ReadContext(route.Conversation!.Value,result));
                    default: ApiProjection.RequireEmptyAck(result); return new UiResult(true,"Готово.");
                }
            },cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { throw; }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.BadRequest)
        { return new(false,"Сервер отклонил запрос. Проверьте ввод и доступ.","server_rejected"); }
        catch (OperationCanceledException) when (!dispatched) { throw; }
        catch (Exception e) when (dispatched && e is (OperationCanceledException or TimeoutException or HttpRequestException or JsonException))
        {
            return route.Mutation
                ? new(false,"Результат неизвестен. Проверьте состояние перед повтором.","outcome_unknown")
                : new(false,"Не удалось получить данные.","read_failed");
        }
    }
}
