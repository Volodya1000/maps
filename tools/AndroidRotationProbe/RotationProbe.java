package by.maps.rotationprobe;
import android.app.*;
import android.os.*;
import android.view.*;
import android.graphics.Bitmap;
import java.io.*;
public class RotationProbe extends Instrumentation {
 private Bundle args;
 public void onCreate(Bundle b){ args=b; super.onCreate(b); start(); }
 public void onStart(){
  Bundle result=new Bundle();
  try {
   String out=args.getString("out","/sdcard/rotation-probe");
   getUiAutomation().executeShellCommand("mkdir -p "+out+" && chmod 777 "+out).close();
   Thread.sleep(1000);
   save(out,"before.png");
   double cx=240,cy=330,r=110;
   long down=SystemClock.uptimeMillis();
   MotionEvent.PointerProperties[] pp=new MotionEvent.PointerProperties[2];
   for(int i=0;i<2;i++){pp[i]=new MotionEvent.PointerProperties();pp[i].id=i;pp[i].toolType=MotionEvent.TOOL_TYPE_FINGER;}
   send(down,MotionEvent.ACTION_DOWN,1,pp,cx,cy,r,0);
   send(down,MotionEvent.ACTION_POINTER_DOWN | (1<<MotionEvent.ACTION_POINTER_INDEX_SHIFT),2,pp,cx,cy,r,0);
   for(int i=1;i<=60;i++){
    send(down,MotionEvent.ACTION_MOVE,2,pp,cx,cy,r,i*Math.PI/30);
    Thread.sleep(8);
    if(i%3==0) save(out,String.format("frame-%02d.png",i));
   }
   send(down,MotionEvent.ACTION_POINTER_UP | (1<<MotionEvent.ACTION_POINTER_INDEX_SHIFT),2,pp,cx,cy,r,Math.PI*2);
   send(down,MotionEvent.ACTION_UP,1,pp,cx,cy,r,Math.PI*2);
   Thread.sleep(1500);save(out,"settled.png");
   result.putString("result","60 two-pointer moves completed");finish(Activity.RESULT_OK,result);
  } catch(Exception e){result.putString("error",e.toString());finish(Activity.RESULT_CANCELED,result);}
 }
 private void send(long down,int action,int n,MotionEvent.PointerProperties[] pp,double cx,double cy,double r,double angle){
  MotionEvent.PointerCoords[] pc=new MotionEvent.PointerCoords[n];
  for(int i=0;i<n;i++){pc[i]=new MotionEvent.PointerCoords();pc[i].x=(float)(cx+(i==0?1:-1)*r*Math.cos(angle));pc[i].y=(float)(cy+(i==0?1:-1)*r*Math.sin(angle));pc[i].pressure=1;pc[i].size=0.1f;}
  MotionEvent e=MotionEvent.obtain(down,SystemClock.uptimeMillis(),action,n,pp,pc,0,0,1,1,0,0,InputDevice.SOURCE_TOUCHSCREEN,0);
  if(!getUiAutomation().injectInputEvent(e,true))throw new IllegalStateException("Input rejected");e.recycle();
 }
 private void save(String out,String name)throws Exception{Bitmap b=getUiAutomation().takeScreenshot();try(FileOutputStream s=new FileOutputStream(out+"/"+name)){b.compress(Bitmap.CompressFormat.PNG,100,s);}b.recycle();}
}
