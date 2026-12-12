# GFX Library: Input (gfx.input)
Part of the [GFX library](specs-gfx-library.md): [Core](specs-gfx-core.md) · **Input** · [2D](specs-gfx-g2d.md) · [3D](specs-gfx-g3d.md) · [UI](specs-gfx-ui.md)

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file.

## 8. Input
- Decided (2026-11-29): input is part of gfx, in the namespace gfx.input. The OS gives the keyboard and mouse events to a window: if there is no window there are no events, so a separate library would have nothing to read from
- The window events (close, resize, focus, minimize, restore) stay in gfx.core ([2.3](specs-gfx-core.md#23-window-events)); the keyboard, the mouse and similar input are here
- A program without a window (a console program) keeps `Root.Console.readKey()` of the standard library, which gives only a few keys
- The reference is Godot (its InputMap and actions)
- Decided (2026-11-29): the windows and the input come from the OS through GLFW, for now (the desktop targets: Windows, Linux, macOS). GLFW gives the keyboard, the mouse, the joypads (with gamepad mappings) and the typed text, and creates the Vulkan surfaces. Touch, pen, gestures, motion sensors and the mobile and web targets come later, with a backend of their own; until then those devices never fire. GLFW stays inside gfx: no GLFW type reaches a program

### 8.1 Input events
- The input events are what the devices send: a click, a move of the mouse, a key pressed, a joystick (buttons and axes)

### 8.2 Actions
- An action is a name mapped to input events: the program asks about the name, not about the device. Several events can be mapped to the same action (as in Godot: Space and the button A of a joypad can both be `"jump"`)
- For each action the library tells:
  - if it is active now (pressed)
  - if it has just become active (just pressed)
  - if it has just been released (just released)

### 8.3 The Input class
- The class is `Input`
- An action is declared by name, with its type, and the input events are added to it:

```
class gfx.input.Input {
	public static fun &InputAction defineAction(string actionName, ActionType type) {}
	public static fun bool removeAction(string actionName) {}
	public static fun bool removeAction(InputAction action) {}
}

class gfx.input.InputAction {
	public fun add(InputEvent event) {}
	public fun bool remove(InputEvent event) {}
}

&InputAction action = Input.defineAction("Left", ActionType.Press)
action.add(InputEvent.key(Key.A))
action.add(InputEvent.mouse(MouseButton.Left))
```

```
enum ActionType { Immediate, Press, Analog, Vector2, Bits }
```
- `Immediate`: an action that happens only once: it has no duration, cannot be held down and has no release; it arrives as a signal (example: the close button of the window)
- `Press`: an action like a button: it is pressed, can be kept pressed, and then released (a key, a mouse button)
- `Analog`: an action that gives a value (the X coordinate of the mouse, how much the joystick is pushed north)
- `Vector2`: two analog values together (the mouse position on the screen or in the window, a mouse or touch movement)
- `Bits`: a digital value made of several bits read together (a sensor that tells which of its 10 lights was interrupted, a set of buttons)

### 8.4 InputEvents
- An input event is a small value: the device and a code. No generics and no objects: 8 bytes copied by value, and a struct of natives can be a map key (6.8), so the library finds the actions of an incoming event with one lookup
- Each device has its own enum for the codes (`Key`, `MouseButton`, ...); static creators keep the calls readable
- A position and a movement are two different input events (`MousePosition`, `MouseMove`). The position is in pixels, or normalized from 0,0 (top-left) to 1,1 (bottom-right) of the window (`MousePositionNormalized`)
- The type of the value an event gives (`resultType`) follows from its device: a read-only property, not a stored field, so the struct stays 8 bytes and an event has one key

```
public enum u8 InputDevice {
  Keyboard,          // a key: Key
  MouseButton,       // a button: MouseButton (left, right, middle, extra buttons)
  MouseWheel,        // a wheel step: up, down, left, right
  MouseMove,         // the movement since the previous frame (Vector2)
  MousePosition,     // the position in the window, in pixels (Vector2)
  MousePositionNormalized,   // the position in the window from 0,0 (top-left) to 1,1 (bottom-right) (Vector2)
  JoypadButton,      // a button: JoypadButton
  JoypadAxis,        // a stick axis or a trigger: JoypadAxis (Analog)
  Touch,             // a finger down or up, by finger index
  TouchDrag,         // the movement of a finger (Vector2)
  Pen,               // a stylus: position, pressure, tilt
  Gesture,           // pinch, pan, rotate (trackpad, touch screen)
  MotionSensor,      // accelerometer, gyroscope (phones, some joypads)
  Text               // a character typed, after the keyboard layout and the IME (not a key)
}

public struct<fixed> InputEvent {
  InputDevice device,
  u32 code,                // a Key, a MouseButton... depending on the device
  public ActionType resultType { R: { ... } }   // from the device: Press for keys and buttons, Analog for an axis, Vector2 for a position or a movement, Immediate for a single signal

  public static fun InputEvent key(Key k)
  public static fun InputEvent mouse(MouseButton b)
  public static fun InputEvent mouseMove()
  public static fun InputEvent mousePosition()
  public static fun InputEvent mousePositionNormalized()
  public static fun InputEvent mouseWheel(WheelDirection d)
  public static fun InputEvent mouseWheel()
  public static fun InputEvent text()
  ...
}

public enum WheelDirection { Up, Down, Left, Right }
```
- The mouse wheel: `mouseWheel(d)` is one direction, pressed in the frames that got a step that way (a `Press` action: just pressed in that frame, released in the next one without steps); its analog value is the number of steps of the frame (a smooth wheel or a touchpad gives fractions). `mouseWheel()` is the wheel as a `Vector2`: the steps of the frame, x to the right, y up. A horizontal or tilting wheel gives Left and Right
- The typed text: `text()` is pressed in the frames where characters were typed; the characters are read with `Input.typedText()` (8.6). Enter, Tab, Backspace and the other control keys are keys (`Key`), not text
- The list of devices is a proposal: Keyboard, mouse, joypad and touch are the base; Pen, Gesture, MotionSensor and Text follow what Godot has (InputEventMagnifyGesture, InputEventPanGesture, the accelerometer and the gyroscope, the unicode of a key event). MIDI (Godot has InputEventMIDI) is left out for now
- A joypad and a joystick are the same device here (as in Godot): buttons and axes

### 8.5 Frames
- The frame is `ctx.update()`: it collects the OS window messages (2.3) and updates the input state. "Just pressed" and "just released" are relative to the previous `ctx.update()`

### 8.6 Checking the actions
Each query takes the action or its name:

```
public static fun bool isActionPressed(InputAction a)
public static fun bool isActionPressed(string a)
public static fun bool isActionJustPressed(InputAction a)
public static fun bool isActionJustPressed(string a)
public static fun bool isActionReleased(InputAction a)
public static fun bool isActionReleased(string a)
public static fun r64 getAnalogActionValue(InputAction a)    // the value of an analog action
public static fun r64 getAnalogActionValue(string a)
public static fun Vec2 getVectorActionValue(InputAction a)   // the value of a 2d analog action
public static fun Vec2 getVectorActionValue(string a)
public static fun string typedText()                          // the characters typed since the previous ctx.update(), in order
```

### 8.7 Actions as events
- Only in the multitasking version of gfx (Dflat spec 15.8: gfx is built with `multitasking=both`): a program without `Root.Tasks` links the other version, which has no `addActionEvent`, `ActionTrigger` or `InputActionData`
- The program can tell the input system to fire a multitasking event (Event, Dflat spec 20.4) when an action is triggered, so a task can wait on it instead of checking the action every frame
- The event is attached to an action: `Input.addActionEvent` takes the name of the event, the action (as the queries, by the `InputAction` or by its name) and what triggers it
- What triggers the event: just pressed, just released (a `Press` action), the signal (an `Immediate` action), a change of the value (an `Analog`, `Vector2` or `Bits` action). The type of the action alone is not enough to choose (a `Press` action can fire on just pressed, on just released, or on both), so it is a parameter
- The trigger is a bitfield: several cases can be asked together (`ActionTrigger.JustPressed | ActionTrigger.JustReleased`), and the data of the event says which one fired

```
public bitfield8 ActionTrigger { JustPressed: 0, JustReleased: 1, Change: 2 }

Event<InputActionData> ev = Input.addActionEvent(string eventName, InputAction action, ActionTrigger trigger)
Event<InputActionData> ev = Input.addActionEvent(string eventName, string actionName, ActionTrigger trigger)
```
- The data of the event is one struct for every type of action: small and aligned (32 bytes). The action is its sender (`Sender<InputAction>`, Dflat spec 20.4.6): the id of the action, not a reference or a copy (the data of an event holds no object, 20.4.2). A task can take only the events of one action with `from`
- Two `r64` and a `u32` cover all the values: a `Press` action gives 1 or 0 in `x`, an `Analog` action its value in `x`, a `Vector2` action `x` and `y`, a `Bits` action its bits in `bits`; an `Immediate` action gives none

```
public struct<fixed> InputActionData {
  Sender<InputAction> action,   // u64: the id of the action that fired
  r64 x,                        // Analog: the value; Vector2: x; Press: 1 or 0
  r64 y,                        // Vector2: y
  u32 bits,                     // Bits: the bits of the value (up to 32)
  InputDevice source,           // u8: the device of the input event that triggered it
  ActionTrigger trigger         // bitfield8: the case that fired
}                               // struct<fixed>: the C layout, fields never reordered; 8 + 8 + 8 + 4 + 1 + 1 = 30, 32 bytes aligned on 8

var mm = Input.defineAction("move", ActionType.Vector2)
mm.add(InputEvent.mouseMove())
Event<InputActionData> moved = Input.addActionEvent("MouseMove", mm, ActionTrigger.Change)

while true {
  wait on moved from mm as m {
    label.text = $"Mouse position: {m.x}, {m.y} - From {m.source}"
  }
}
```

### 8.10 Examples
```
import gfx.core
import gfx.input

GfxCtx ctx = GfxCtx()
Window win = ctx.createWindow("Game", 800, 600, null)

// the actions: a name, a type, and the input events mapped to it
&InputAction jump = Input.defineAction("jump", ActionType.Press)
jump.add(InputEvent.key(Key.Space))
jump.add(InputEvent.joypadButton(JoypadButton.A))

&InputAction look = Input.defineAction("look", ActionType.Vector2)
look.add(InputEvent.mouseMove())

Input.defineAction("fire", ActionType.Press).add(InputEvent.mouse(MouseButton.Left))

// the game loop: every ctx.update() is a frame (8.5)
while true {
  ctx.update()
  if Input.isActionJustPressed(jump) { player.jump() }
  if Input.isActionPressed("fire") { player.fire() }
  Vec2 delta = Input.getVectorActionValue(look)
  camera.turn(delta)
}

// remapping while the program runs
jump.remove(InputEvent.key(Key.Space))
jump.add(InputEvent.key(Key.W))
Input.removeAction("fire")

// an action as a multitasking event (8.7): a task waits on it instead of checking every frame
&InputAction pauseAction = Input.defineAction("pause", ActionType.Press)
pauseAction.add(InputEvent.key(Key.Escape))
Event<InputActionData> pause = Input.addActionEvent("game.pause", pauseAction, ActionTrigger.JustPressed)
wait on pause as data {
  menu.open()
}
```

### 8.11 Full definition of classes
```
namespace gfx.input

public enum ActionType { Immediate, Press, Analog, Vector2, Bits }

public enum u8 InputDevice {
  Keyboard, MouseButton, MouseWheel, MouseMove, MousePosition, MousePositionNormalized, JoypadButton, JoypadAxis, Touch, TouchDrag, Pen, Gesture, MotionSensor, Text
}

public struct<fixed> InputEvent {
  InputDevice device,
  u32 code,                                       // a Key, a MouseButton... depending on the device

  public ActionType resultType { R: { ... } }     // from the device (8.4)

  public static fun InputEvent key(Key k)
  public static fun InputEvent mouse(MouseButton b)
  public static fun InputEvent mouseWheel(WheelDirection d)
  public static fun InputEvent mouseWheel()        // Vector2: x to the right, y up
  public static fun InputEvent text()
  public static fun InputEvent mouseMove()
  public static fun InputEvent mousePosition()
  public static fun InputEvent mousePositionNormalized()
  public static fun InputEvent joypadButton(JoypadButton b)
  public static fun InputEvent joypadAxis(JoypadAxis a)
  ...                                             // touch, pen, gesture, motion sensor
}

public enum WheelDirection { Up, Down, Left, Right }

public class InputAction {
  public readonly string name
  public readonly ActionType type

  public fun add(InputEvent event)
  public fun bool remove(InputEvent event)
}

public class Input {
  // the actions (8.3)
  public static fun &InputAction defineAction(string actionName, ActionType type)
  public static fun bool removeAction(string actionName)
  public static fun bool removeAction(InputAction action)

  // the queries (8.6)
  public static fun bool isActionPressed(InputAction a)
  public static fun bool isActionPressed(string a)
  public static fun bool isActionJustPressed(InputAction a)
  public static fun bool isActionJustPressed(string a)
  public static fun bool isActionReleased(InputAction a)
  public static fun bool isActionReleased(string a)
  public static fun r64 getAnalogActionValue(InputAction a)
  public static fun r64 getAnalogActionValue(string a)
  public static fun Vec2 getVectorActionValue(InputAction a)
  public static fun Vec2 getVectorActionValue(string a)
  public static fun string typedText()

  // the actions as events (8.7)
  public static fun Event<InputActionData> addActionEvent(string eventName, InputAction action, ActionTrigger trigger)
  public static fun Event<InputActionData> addActionEvent(string eventName, string actionName, ActionTrigger trigger)
}

public bitfield8 ActionTrigger { JustPressed: 0, JustReleased: 1, Change: 2 }

public struct<fixed> InputActionData { Sender<InputAction> action, r64 x, r64 y, u32 bits, InputDevice source, ActionTrigger trigger }   // 8.7
```

# Open items
- Analog input (a joystick axis, a trigger): Godot gives each action a strength from 0 to 1, with a dead zone, and builds axes and vectors from pairs of actions (`getAxis`, `getVector`)
- What an `Immediate` action answers to the three queries (probably only "just pressed", for one frame)
- `Analog` and `Vector2`: a position or a movement (delta) since the previous frame; whether a joystick stick is a `Vector2` and a trigger an `Analog`
- An `InputAction` the program still holds after `removeAction`: what its queries answer (always inactive, or an exception); `removeAction` returns false when the action is not there
- The values of the enums `Key`, `MouseButton`, `JoypadButton`, `JoypadAxis`
- Several joypads and several fingers: how the event says which one (an index in the code, or a field)
- Changing the actions while the program runs: the change counts from the next frame, or at once
- Who owns an `InputAction`: the `Input` class (the program gets a reference) or the program; with static methods, which window the events come from when there are several
- A second `defineAction` with the same name: an error, or the existing action
- `addActionEvent`: the trigger of an `Immediate` action (proposal: `JustPressed`) and the triggers that do not fit the type of the action (`Change` on a `Press` action: an error, or both edges); when it fires (at `ctx.update()`); how an event is removed (with its action, or on its own)
- `source`: the device only, or the whole `InputEvent` that triggered the action (which key, which button)
