from pathlib import Path
from PIL import Image,ImageDraw,ImageFont
r=Path(__file__).resolve().parents[1]; out=r/'References/Stage4';out.mkdir(exist_ok=True)
base=Image.open(r/'References/Stage1/Main-normal-mock-1360x860.png').convert('RGB');base=base.resize((1360,860));base=Image.blend(base,Image.new('RGB',base.size,'#101018'),.52);d=ImageDraw.Draw(base)
F='/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf';B='/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf'
def text(x,y,t,z=14,c='#F5F0F6',b=False): d.text((x,y),t,font=ImageFont.truetype(B if b else F,z),fill=c)
def box(x,y,w,h,fill='#34343F',rad=10,outline=None):d.rounded_rectangle((x,y,x+w,y+h),radius=rad,fill=fill,outline=outline,width=1)
box(386,67,588,725,'#22222C',15,'#504850');text(412,87,'Настройки Alo',24,b=True);text(412,125,'Устройства, оформление и звуки',13,'#B6A9BD');box(412,154,536,42,'#34343F');text(426,166,'Звуки событий');text(921,165,'⌄');text(412,216,'Звуки событий',22,b=True);text(412,250,'28 фирменных сигналов Alo',14,'#B6A9BD');text(412,283,'Общая громкость',14,b=True);d.rounded_rectangle((420,320,940,325),radius=3,fill='#605662');d.rounded_rectangle((420,320,524,325),radius=3,fill='#FFBF89');d.ellipse((515,313,533,331),fill='#FFBF89');text(412,340,'0%',12,'#B6A9BD');text(661,340,'20%',15,'#FFBF89',True);text(910,340,'100%',12,'#B6A9BD')
for x,w,t in [(412,152,'Включить все'),(572,152,'Выключить все'),(732,80,'Стоп')]:box(x,373,w,35);text(x+10,383,t,12)
text(412,428,'СООБЩЕНИЯ',12,'#B6A9BD',True)
for i,t in enumerate(['Новое сообщение','Сообщение отправлено','Личное сообщение','Упоминание']):
 y=452+i*53;box(412,y,536,47);text(425,y+15,t,14);box(810,y+13,45,22,'#FFBF89',11);d.ellipse((834,y+15,852,y+33),fill='#322727');box(890,y+7,44,33,'#46424D');text(903,y+14,'▶',14,'#FFBF89')
box(412,730,259,40,'#FFBF89');text(493,741,'Сохранить',14,'#322727',True);box(686,730,262,40);text(785,741,'Отмена',14);text(390,808,'МАКЕТ · 1360×860 · 100% · НЕ СНИМОК WINUI',14,'#FFBF89',True);base.save(out/'Sound-settings-20pct-mock-1360x860.png')
