namespace ChordOrgan.Core;
using static System.Math;
using System.Collections.Concurrent;

// Generated "vintage rhythm box" accompaniment (drums, bass and organ comping), ported from ChatGPT's VintageBox test build.

// Hex digits refer to sixteenth notes. Capitals in the bass part indicate fifths.
public sealed record BoxPattern(string Name,int Speed,string Kick,string Snare,string Hat,string Block,string Bass,string Fifth,string Comp,int Beats=4,double Swing=0)
{
    public static readonly BoxPattern[] Bank = {
      new("Bossa",132,"068e","369","02468ace","49c","06","8e","036ad"),
      new("Cha-Cha",120,"08a","4c","0268acde","048acd","0a","6c","26acd"),
      new("Mambo",144,"06a","4c","02468ace","036ae","0a","6e","36ad"),
      new("Samba",154,"378bf","49c","01235679abdf","26ad","07","8f","0259be"),
      new("Tango",118,"048bc","37bf","048c","bc","08b","4c","047bc"),
      new("Rumba",96,"06a","4b","0268ace","036ac","0a","68","369c"),
      new("Beguine",108,"078","3ac","02468ace","269e","07","8c","037ace"),
      new("Waltz",112,"0","48","02468a","a","0","","48",3),
      new("March",116,"08","47cef","048c","26ae","08","4c","48c"),
      new("Polka",132,"08","4c","048c","6e","0","8","4c"),
      new("Foxtrot",114,"048c","4c","0468ce","2a","08","4c","46ce",4,.17),
      new("Swing",136,"08","4c","0468ce","6e","0c","48","269e",4,.32),
      new("Rock",112,"068a","4c","02468ace","e","068","ae","0268ac"),
      new("Slow Rock",76,"08a","4c","02468ace","6e","08","6e","048c",4,.33),
      new("16 Beat",104,"039a","47c","0123456789abcdef","6d","039","6e","257ad"),
      new("Jazz",148,"0a","7c","0468ce","49","08","4c","36c",4,.33),
      new("Western",124,"08","4c","02468ace","2a","0","8","46ce",4,.12),
      new("Break Beat",116,"028a|027a","4c|4e","02468ace|02468ace","","08|07","a|a","36b|369",8,.025),
      new("Boom Bap",90,"039|06ab","4c|4c","02468ace|02468ace","","09|06","6|a","27|3a",8,.15),
      new("House",122,"048c","4c","26ae","79f","26a","e","26ae")
    };
    public const int MinBpm = 50, MaxBpm = 200;
    /// <summary>Chosen tempo per pattern name (saved in settings). Missing = the pattern's own Speed.</summary>
    public static readonly ConcurrentDictionary<string,int> Tempos = new(StringComparer.OrdinalIgnoreCase);
    public int TempoNow => Tempos.TryGetValue(Name, out var b) ? Clamp(b, MinBpm, MaxBpm) : Speed;
    public static void LoadTempos(IDictionary<string,int>? saved)
    {
        Tempos.Clear();
        if (saved == null) return;
        foreach (var kv in saved) if (Bank.Any(p => p.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))) Tempos[kv.Key] = Clamp(kv.Value, MinBpm, MaxBpm);
    }
    public static Dictionary<string,int> SaveTempos() => Tempos.ToDictionary(kv => kv.Key, kv => kv.Value);
    public StyleData Make(int sr,int bpm)=>new(){Id="box-"+Name,Name="V · "+Name,Source="vintage",Signature="box-"+Name,Order=10000+Array.IndexOf(Bank,this),SampleRate=sr,LoopFrames=(int)Round(sr*60.0*Beats/bpm),BeatsPerLoop=Beats,BpmOverride=bpm,Pattern=this};
    public float[][] Render(int sr,int length)
    {
        double beat=length/(double)Beats/sr;
        var rng=new Random(1973);
        float[] Tone(double duration,Func<double,double> wave){
            var a=new float[(int)(duration*sr)];
            for(int i=0;i<a.Length;i++){double t=i/(double)sr;a[i]=(float)(wave(t)*Min(1,t*850)*Min(1,(duration-t)*110));}
            return a;
        }
        bool breaks=Name=="Break Beat", hip=Name=="Boom Bap";
        void Mix(float[] bus,string steps,float[] sound,double level,double delay=0){
            int bar=0;
            
            foreach(char ch in steps){
                if(ch=='|'){bar++;continue;}
                int k=16*bar+Convert.ToInt32(ch.ToString(),16);
                int start=(int)Round((k/4.0+(k%4==2?Swing/2:(hip||breaks)&&k%2==1?Swing/4:0))*beat*sr+delay*sr);
                float gain=(float)(level*(k%4==0?1:k%2==0?.85:.69));
                for(int j=0;j<sound.Length;j++)bus[(start+j)%length]+=gain*sound[j];
            }
        }
        var drums=new float[length];
        if(breaks || hip){
            // Two bars. Ghost strokes, late backbeats and separate cymbal tails.
            double Noise()=>rng.NextDouble()*2-1;
            double last=0, body=0;
            var kick=Tone(.41,t=>(Sin(Tau*(hip?51:57)*t+8*(1-Exp(-62*t)))+.26*Noise()*Exp(-320*t))*Exp(-(hip?10:13)*t));
            var sn=Tone(.31,t=>{
                double n=Noise(); body+=.58*(n-body);
                return (.61*Sin(Tau*(hip?168:202)*t)+.24*Sin(Tau*337*t))*Exp(-27*t)
                    +1.35*body*Exp(-(hip?22:16)*t)+.35*n*Exp(-56*t);
            });
            float[] Metal(double len,double decay)=>Tone(len,t=>{
                double n=Noise(), high=n-last; last=n;
                return (.47*high+.14*Sin(32227*t)+.09*Sin(45443*t))*Exp(-decay*t);
            });
            Mix(drums,Kick,kick,hip?.72:.81);
            Mix(drums,Snare,sn,breaks?.61:.52,hip?.014:.002);
            Mix(drums,breaks?"79f|79c":"b|7f",sn,breaks?.24:.13,.004);
            Mix(drums,breaks?"|d":"|2",kick,.32);
            Mix(drums,Hat,Metal(.12,hip?43:32),hip?.134:.18);
            Mix(drums,breaks?"6e|6":"|e",Metal(.25,14),hip?.088:.145);
            if(breaks){
                Mix(drums,"0|",Metal(.65,6),.145);
                Mix(drums,"|a",Metal(.44,8),.22);
            }
            double warm=0;
            for(int j=0;j<length;j++){
                warm+=(hip?.53:.86)*(drums[j]-warm);
                drums[j]=(float)(.79*Tanh((hip?1.53:1.89)*warm));
            }
        } else {
        Mix(drums,Kick,Tone(.32,t=>Sin(Tau*61*t+6*(1-Exp(-75*t)))*Exp(-15*t)),.46);
        Mix(drums,Snare,Tone(.21,t=>(.44*Sin(Tau*185*t)+rng.NextDouble()*2-1)*Exp(-21*t)),.29);
        double prev=0;
        Mix(drums,Hat,Tone(.11,t=>{double n=rng.NextDouble()-.5,h=n-prev;prev=n;return h*Exp(-38*t);}),.18);
        Mix(drums,Block,Tone(.085,t=>(Sin(Tau*824*t)+.5*Sin(Tau*1215*t))*Exp(-57*t)),.14);
        }
        var result=new float[21][];
        int[] roots={0,-5,2,-3,4,5,-2};
        for(int i=0;i<21;i++){
            var mono=(float[])drums.Clone();
            double F(int n)=>Tau*440*Pow(2,(36+roots[i/3]+n-69)/12.0);
            float[] Low(int n)=>Tone(hip?1.12*beat:Min(.39,.64*beat),t=>(Sin(F(n)*t)+.28*Sin(2*F(n)*t)+.09*Sin(3*F(n)*t))*Exp(-5*t)*(1-Exp(-220*t)));
            Mix(mono,Bass,Low(0),hip?.40:.31);Mix(mono,Fifth,Low(7),.29);
            int[] notes=i%3==2?new[]{0,4,7,10}:new[]{0,i%3==1?3:4,7};
            double len=hip?.72*beat:breaks?.27*beat:Min(.48,beat*(Name is "Slow Rock" or "Waltz" or "Beguine"?.81:.39));
            foreach(int n in notes){
                double w=F(24+n-(roots[i/3]+n>9?12:0));
                var key=Tone(len,t=>(Sin(w*t)+.32*Sin(2*w*t)+.16*Sin(3*w*t)+.23*Sin(w*1.003*t))*(1-Exp(-260*t))*Exp(-1.28*t/len));
                Mix(mono,Comp,key,(hip?.135:.167)/Sqrt(notes.Length));
            }
            var stereo=result[i]=new float[length*2];
            for(int j=0;j<length;j++)stereo[2*j]=stereo[2*j+1]=(float)Tanh(1.24*mono[j]);
        }
        return result;
    }
}

