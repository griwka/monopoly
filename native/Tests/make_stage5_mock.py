from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
r=Path(__file__).resolve().parents[1]
# Illustration of layout, not a Windows screenshot. Segoe UI is unavailable here.
F='/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf'; B='/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf'
def font(n,b=False):return ImageFont.truetype(B if b else F,n)
bg='#272731';side='#22222C';panel='#34343F';accent='#FFBF89';ink='#F5F0F6';muted='#B6A9BD';err='#F28B91'
canvas=Image.new('RGB',(1740,1170),'#191920'); d=ImageDraw.Draw(canvas)
d.text((20,13),'ALO / DESKTOP — ЭТАП 5',font=font(24,True),fill=accent)
d.text((20,46),'Схематичные макеты • 850 × 540 DIP • условные 100% • не снимки запущенного приложения',font=font(16),fill=muted)
logo=Image.open(r/'Alo.Setup/Assets/app-256.png').convert('RGBA');logo.thumbnail((106,106))
for i,(title,desc,step) in enumerate([('Будь на связи.','Сообщения, звонки и трансляции в одном приложении.',0),('Параметры установки','Выберите папку для установки Alo.',1),('Устанавливаем Alo','Распаковка клиента и создание ярлыков Windows.',2),('Alo готов!','Клиент установлен. Откройте Alo из меню «Пуск».',3)]):
 x=15+(i%2)*865;y=80+(i//2)*545
 d.rounded_rectangle((x,y,x+850,y+530),radius=10,fill=bg,outline='#514854');d.rectangle((x+1,y+1,x+849,y+32),fill='#191920');d.text((x+14,y+8),'Установка Alo',font=font(13),fill=ink);d.text((x+818,y+6),'×',font=font(18),fill=muted)
 d.rectangle((x+1,y+33,x+245,y+529),fill=side);canvas.paste(logo,(x+68,y+57),logo);d.text((x+27,y+183),'Alo',font=font(42,True),fill=accent);d.text((x+27,y+237),'На связи без шума.',font=font(15),fill=muted)
 for j,name in enumerate(['Приветствие','Параметры','Установка','Готово']):
  yy=y+294+j*43;d.ellipse((x+27,yy,x+39,yy+12),fill=accent if i==j else '#514854');d.text((x+51,yy-5),f'0{j+1}  {name}',font=font(15,j==i),fill=accent if j==i else muted)
 d.text((x+27,y+493),'WINDOWS  •  x64',font=font(13),fill=muted)
 xx=x+277;d.text((xx,y+77),title,font=font(30,True),fill=ink);d.text((xx,y+135),desc,font=font(16),fill=muted)
 if i==0:
  d.rounded_rectangle((xx,y+185,x+817,y+260),radius=8,fill=panel);d.text((xx+16,y+198),'Windows x64 • нативный клиент WinUI 3',font=font(16,True),fill=ink);d.text((xx+16,y+229),'Демонстрационные данные',font=font(15),fill=muted)
 elif i==1:
  d.rounded_rectangle((xx,y+192,x+703,y+233),radius=5,fill=panel);d.text((xx+9,y+204),'%LOCALAPPDATA%\\Programs\\Alo',font=font(14),fill=ink);d.rounded_rectangle((x+713,y+192,x+817,y+233),radius=5,fill=panel);d.text((x+726,y+204),'Обзор…',font=font(15),fill=ink);d.text((xx,y+265),'☑  Создать ярлык на рабочем столе',font=font(16),fill=accent);d.text((xx,y+311),'Ярлык «Пуск» создаётся автоматически.',font=font(15),fill=muted)
 elif i==2:
  d.rounded_rectangle((xx,y+207,x+817,y+229),radius=10,fill=panel);d.rounded_rectangle((xx,y+207,xx+int(540*.68),y+229),radius=10,fill=accent);d.text((xx,y+247),'Выполнено 68%',font=font(16),fill=ink)
 else:
  d.text((xx,y+204),'✓  Установка завершена',font=font(20,True),fill='#78D9B3');d.text((xx,y+265),'☑  Запустить Alo после установки',font=font(16),fill=accent)
 for label,left,fill,color in [(('Отмена' if i==2 else 'Закрыть' if i in (0,3) else 'Назад'),x+485,panel,ink),(['Далее →','Установить','Установка…','Запустить Alo'][i],x+646,accent,'#30272A')]:
  d.rounded_rectangle((left,y+466,left+153,y+506),radius=7,fill=fill);bb=d.textbbox((0,0),label,font=font(15,True));d.text((left+(153-(bb[2]-bb[0]))/2,y+477),label,font=font(15,True),fill=color)
canvas.save(r/'References/Stage5/Setup-flow-mock.png')
