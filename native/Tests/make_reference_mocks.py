from pathlib import Path
from PIL import Image,ImageDraw,ImageFont
R=Path(__file__).resolve().parents[1]; A=R/'Alo.Client/Assets'; O=R/'References/Stage3'; O.mkdir(exist_ok=True)
W,H=1360,860; bg='#272731';side='#22222c';rail='#191920';panel='#34343f';ink='#f5f0f6';muted='#b6a9bd';accent='#ffbf89';green='#78d9b3';line='#484852'
font='/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf';bold='/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf'
def canvas():
 global im,d
 im=Image.new('RGB',(W,H),bg);d=ImageDraw.Draw(im);d.rectangle((0,0,W,34),fill=rail);paste('logo.png',(16,6),22,22);t(46,8,'Alo',14,ink,True);t(490,9,'МАКЕТ · НЕ СНИМОК WINUI · 1360×860 / 100%',12,muted);t(1270,7,'−   □   ×',16,muted)
def t(x,y,s,size=14,color=ink,b=False):d.text((x,y),s,font=ImageFont.truetype(bold if b else font,size),fill=color)
def box(x,y,w,h,fill=panel,r=12,outline=None):d.rounded_rectangle((x,y,x+w,y+h),radius=r,fill=fill,outline=outline,width=1)
def paste(f,xy,w,h):
 p=Image.open(A/f).convert('RGBA');p.thumbnail((w,h));im.paste(p,(xy[0]+(w-p.width)//2,xy[1]+(h-p.height)//2),p)
def btn(x,y,w,s,primary=False):box(x,y,w,36,accent if primary else panel,9,line if not primary else None);t(x+12,y+9,s,13,'#322727' if primary else ink,primary)
def shell(title,sub):
 d.rectangle((0,34,74,H),fill=rail);d.rectangle((74,34,328,H),fill=side);d.rectangle((1150,34,W,H),fill=side);paste('logo.png',(20,52),34,34);paste('Icons/01-interface/friends.png',(20,112),34,34);box(13,165,48,48,'#463b42');t(28,176,'M',19,accent,True);btn(13,224,48,'+');paste('Icons/01-interface/link.png',(20,276),34,34)
 d.rectangle((74,34,328,154),fill='#513d4d');paste('banner.png',(74,34),254,120);t(90,49,'Alo / пространство',12,accent);t(90,114,'Monopoliya',21,ink,True);btn(86,166,230,'Пригласить друзей');t(92,214,'Владелец сообщества',12,muted);btn(86,240,230,'Настройки сообщества');t(92,290,'ТЕКСТОВЫЕ КАНАЛЫ',11,muted,True);box(86,313,230,38,'#463b42',8);t(99,323,'#  общий');t(99,368,'#  медиа',14,muted);t(99,402,'#  идеи',14,muted);t(92,449,'ГОЛОСОВЫЕ КАНАЛЫ',11,muted,True);t(99,475,'◖  Игровая');box(107,506,32,32,'#675364',10);t(117,512,'A',15,accent,True);t(151,507,'artem',14,ink,True);t(151,524,'Говорит',12,green);t(99,552,'◖  бизнес',14,muted);t(99,582,'◖  Лаунж',14,muted);t(99,615,'+ Добавить канал',14,muted);t(92,655,'ЛИЧНЫЕ СООБЩЕНИЯ',11,muted,True);t(99,680,'artem');t(99,711,'Mira');paste('Avatars/classic.png',(86,805),38,38);t(136,810,'Griwka',14,ink,True);t(136,829,'В сети',12,green)
 d.line((328,96,1150,96),fill=line);t(350,48,title,18,ink,True);t(350,72,sub,12,muted);paste('Icons/01-interface/search.png',(1030,48),24,24);paste('Icons/01-interface/call.png',(1070,48),24,24)
 t(1170,64,'В СЕТИ · 3',11,muted,True)
 for i,n in enumerate(['artem','Griwka','Mira']):
  y=96+50*i;box(1166,y,34,34,'#675364',10);t(1176,y+6,n[0].upper(),15,accent,True);t(1210,y+9,n,14)
def save(name):im.save(O/name)
canvas();paste('logo.png',(638,110),84,84);t(530,211,'Будь на связи.',30,ink,True);t(497,262,'Вход в Alo · демонстрационные данные',15,muted);box(462,310,436,344,panel,16);t(486,332,'Ник или логин',14,muted);box(486,359,388,42,side,9,line);t(498,371,'Griwka');t(486,417,'Пароль (только для демо входа)',14,muted);box(486,442,388,42,side,9,line);btn(486,503,388,'Войти по нику',True);btn(486,550,388,'Войти в существующий аккаунт');t(486,606,'Приглашение не требуется.',13,muted);t(486,625,'Не вводите реальный пароль.',13,muted);save('Auth-mock-1360x860.png')
canvas();shell('Друзья','Контакты и заявки');t(352,120,'Всегда на связи',24,ink,True);t(352,154,'Ваш круг общения',13,muted);btn(352,186,174,'Добавить друга',True)
for i,(n,st) in enumerate([('artem','В сети'),('Mira','В сети')]):
 y=240+142*i;box(352,y,774,132);t(368,y+14,n,16,ink,True);t(368,y+40,st,13,green);btn(368,y+78,100,'Написать',True);btn(480,y+78,104,'Профиль');btn(596,y+78,110,'Позвонить');btn(718,y+78,167,'Демо: входящий')
t(352,537,'ВХОДЯЩИЕ ЗАЯВКИ',12,muted,True);box(352,561,774,122);t(368,575,'Nika',16,ink,True);t(368,601,'Входящий запрос',13,muted);btn(368,635,108,'Принять',True);btn(488,635,125,'Отклонить');t(352,711,'ОТПРАВЛЕННЫЕ ЗАЯВКИ',12,muted,True);t(352,745,'Нет отправленных заявок',14,muted);save('Friends-mock-1360x860.png')
canvas();shell('artem','Личные сообщения');t(352,125,'Переписка с artem',24,ink,True);t(352,166,'Сегодня',12,muted)
box(352,210,38,38,'#675364',12);t(365,218,'A',16,accent,True);t(404,211,'artem',14,ink,True);t(469,215,'18:10',11,muted);t(404,236,'Привет! Сегодня в голос?',14);btn(404,267,95,'Ответить');btn(510,267,48,'♥')
paste('Avatars/classic.png',(352,324),38,38);t(404,326,'Griwka',14,ink,True);t(470,330,'18:11',11,muted);box(404,350,400,34,'#463b42',8);t(414,360,'↳ artem: Привет! Сегодня в голос?',12,accent);t(404,394,'Ало, сейчас покажу новый дизайн.');paste('Emoji/happy.png',(404,421),36,36);btn(404,463,67,'♥ 1');box(404,522,385,94,panel,10);paste('Icons/04-file-types/pdf.png',(418,534),32,32);t(462,535,'Alo-design.pdf · 2343 КБ',14,ink,True);btn(418,572,98,'Скачать',True);t(352,754,'artem печатает… (демо)',12,muted);box(350,784,775,52,panel,13,line);paste('Icons/01-interface/attachment.png',(360,796),26,26);t(406,799,'Написать сообщение',14,muted);paste('Icons/01-interface/emoji.png',(1037,796),24,24);btn(1075,792,42,'→',True);save('DM-mock-1360x860.png')
canvas();shell('Мой профиль','Персонализация');box(352,120,774,155,'#513d4d');paste('Banners/ember-orbit.png',(352,120),774,155);paste('Avatars/gamer.png',(379,226),96,96);paste('Frames/orbit.png',(379,226),96,96);t(376,330,'Griwka',24,ink,True);t(376,369,'● В сети',14,green);t(376,402,'На связи',14);btn(376,448,205,'Редактировать профиль',True);btn(376,498,175,'Вернуться в чат');btn(376,548,247,'Выйти из аккаунта (демо)');save('Profile-mock-1360x860.png')
canvas();shell('Личный звонок','Демонстрация состояний');paste('logo.png',(701,166),76,76);t(704,264,'artem',24,ink,True);t(658,310,'Входящий звонок',16,accent);btn(664,359,170,'Ответить',True);btn(664,409,170,'Отклонить');t(514,485,'Локальная имитация звонка. Микрофон и сеть не используются.',13,muted);save('Call-mock-1360x860.png')
