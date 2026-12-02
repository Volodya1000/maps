package demo;

import android.graphics.Point;
import com.android.uiautomator.core.UiObject;
import com.android.uiautomator.core.UiSelector;
import com.android.uiautomator.testrunner.UiAutomatorTestCase;

public class Pinch extends UiAutomatorTestCase {
    public void testPinch() {
        int x = Integer.parseInt(getParams().getString("x"));
        int y = Integer.parseInt(getParams().getString("y"));
        UiObject screen = new UiObject(new UiSelector().packageName(getParams().getString("app")));
        assertTrue(screen.performTwoPointerGesture(new Point(x - 64, y), new Point(x + 64, y),
                new Point(x - 135, y), new Point(x + 135, y), 35));
    }
}
