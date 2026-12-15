using System.ComponentModel;
using Alo.Client.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
namespace Alo.Client.Controls;
public sealed partial class ParticipantRow:UserControl {
 private Participant? participant; private bool memberList;
 public event EventHandler<Participant>? ParticipantClicked;
 public ParticipantRow(){InitializeComponent();
 RowButton.ContextRequested += (_, args) =>
 {
    if (OnlineVisual is not { } visual) return;
    args.Handled = true;
    OnlinePeerClicked?.Invoke(this, visual);
 };
 Loaded+=(_,_)=>{ConfigureTile();Subscribe();}; Unloaded+=(_,_)=>Unsubscribe();}
 public void SetParticipant(Participant value,bool isMemberList=false){OnlineVisual=null;Unsubscribe();participant=value;memberList=isMemberList;if(IsLoaded)Subscribe();Render();}
 private void Subscribe(){if(participant!=null){participant.PropertyChanged-=Changed;participant.PropertyChanged+=Changed;Render();}}
 private void Unsubscribe(){if(participant!=null)participant.PropertyChanged-=Changed;}
 private void Changed(object? sender,PropertyChangedEventArgs e){void Paint(){if(OnlineVisual==null&&ReferenceEquals(participant,sender))Render();}
 if(DispatcherQueue.HasThreadAccess)Paint();else DispatcherQueue.TryEnqueue(Paint);}
 private static Brush BrushFor(string key)=>(Brush)Application.Current.Resources[key];
 private void Open(object sender,RoutedEventArgs e){if(OnlineVisual is { } visual)OnlinePeerClicked?.Invoke(this,visual);else if(participant!=null)ParticipantClicked?.Invoke(this,participant);}
 private void Render(){if(participant==null)return;var p=participant; NameText.Text=p.Name;Initial.Text=p.Name.Length>0?p.Name[..1].ToUpperInvariant():"?"; ToolTipService.SetToolTip(RowButton,p.Name+" — "+p.Status);
  AvatarImage.Visibility=string.IsNullOrEmpty(p.Avatar)?Visibility.Collapsed:Visibility.Visible;Initial.Visibility=AvatarImage.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;AvatarImage.Source=string.IsNullOrEmpty(p.Avatar)?null:new BitmapImage(new Uri("ms-appx:///Assets/Avatars/"+p.Avatar+".png"));AvatarFrame.Visibility=p.Frame=="none"?Visibility.Collapsed:Visibility.Visible;AvatarFrame.Source=p.Frame=="none"?null:new BitmapImage(new Uri("ms-appx:///Assets/Frames/"+p.Frame+".png"));
  StateText.Text=p.Status;NameText.FontWeight=memberList?Microsoft.UI.Text.FontWeights.Normal:Microsoft.UI.Text.FontWeights.SemiBold;StateText.Visibility=memberList?Visibility.Collapsed:Visibility.Visible;MicIcon.Visibility=memberList&&!p.Muted&&!p.AudibleSpeaking?Visibility.Collapsed:Visibility.Visible;StateText.Foreground=BrushFor(p.AudibleSpeaking?"AloGreen":p.Muted||p.Deafened?"AloRed":"AloMuted");
  AvatarRing.BorderBrush=p.AudibleSpeaking?BrushFor("AloGreen"):new SolidColorBrush(Microsoft.UI.Colors.Transparent);
  MicIcon.Source=new BitmapImage(new Uri("ms-appx:///Assets/Icons/02-voice-stream/"+(p.Muted?"mic-off":p.AudibleSpeaking?"speaking":"mic")+".png"));
  DeafenIcon.Visibility=p.Deafened?Visibility.Visible:Visibility.Collapsed;ShareIcon.Visibility=p.Sharing?Visibility.Visible:Visibility.Collapsed;
  AutomationProperties.SetName(RowButton,p.Name+", "+p.Status);
 }
}
