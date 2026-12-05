// SPDX-License-Identifier: BSD-2-Clause

using GUO.Configuration;
using GUO.Game.Scenes;
using GUO.Game.UI.Controls;
using GUO.Game.UI.Gumps;
using GUO.Input;
using GUO.Renderer;
using GUO.Utility;
using GUO.Compat;
using Godot;
using System.Collections.Generic;
using Control = GUO.Game.UI.Controls.Control;

namespace GUO.Game.Managers
{
    internal static class UIManager
    {
        private static readonly Dictionary<uint, Point> _gumpPositionCache = new Dictionary<uint, Point>();
        private static readonly Control[] _mouseDownControls = new Control[0xFF];


        //private static readonly Dictionary<uint, TargetLineGump> _targetLineGumps = new Dictionary<uint, TargetLineGump>();
        private static Point _dragOrigin;
        private static bool _isDraggingControl;
        private static Control _keyboardFocusControl, _lastFocus;
        private static bool _needSort;
        private static readonly RenderLists _renderLists = new();

        public static float ContainerScale { get; set; } = 1f;

        public static AnchorManager AnchorManager { get; } = new AnchorManager();

        public static LinkedList<Gump> Gumps { get; } = new LinkedList<Gump>();

        public static Control MouseOverControl { get; private set; }

        public static bool IsModalOpen { get; private set; }

        public static bool IsMouseOverWorld
        {
            get
            {
                Point mouse = Mouse.Position;
                Profile profile = ProfileManager.CurrentProfile;

                return profile != null &&
                    Client.Game.UO.GameCursor.AllowDrawSDLCursor &&
                    DraggingControl == null &&
                    MouseOverControl == null &&
                    !IsModalOpen &&
                    Client.Game.Scene.Camera.Bounds.Contains(mouse);
            }
        }

        public static Control DraggingControl { get; private set; }

        public static SystemChatControl SystemChat { get; set; }

        public static PopupMenuGump PopupMenu { get; private set; }

        public static Control KeyboardFocusControl
        {
            get => _keyboardFocusControl;
            set
            {
                if (_keyboardFocusControl != value)
                {
                    _keyboardFocusControl?.OnFocusLost();
                    _keyboardFocusControl = value;

                    if (value != null && value.AcceptKeyboardInput)
                    {
                        if (!value.IsFocused)
                        {
                            value.OnFocusEnter();
                        }
                    }
                }
            }
        }

        public static bool IsDragging => _isDraggingControl && DraggingControl != null;

        public static ContextMenuShowMenu ContextMenu { get; private set; }

        public static void ShowGamePopup(PopupMenuGump popup)
        {
            PopupMenu?.Dispose();
            PopupMenu = popup;

            if (popup == null || popup.IsDisposed)
            {
                return;
            }

            Add(PopupMenu);
        }


        public static bool IsModalControlOpen()
        {
            foreach (Gump control in Gumps)
            {
                if (control.IsModal)
                {
                    return true;
                }
            }

            return false;
        }


        public static void OnMouseDragging()
        {
            HandleMouseInput();

            if (_mouseDownControls[(int) MouseButtonType.Left] != null)
            {
                if (ProfileManager.CurrentProfile == null || !ProfileManager.CurrentProfile.HoldAltToMoveGumps || Keyboard.Alt)
                {
                    AttemptDragControl(_mouseDownControls[(int) MouseButtonType.Left], true);
                }
            }

            if (_isDraggingControl)
            {
                DoDragControl();
            }
        }

        public static void OnMouseButtonDown(MouseButtonType button)
        {
            HandleMouseInput();

            if (MouseOverControl != null)
            {
                if (MouseOverControl.IsEnabled && MouseOverControl.IsVisible)
                {
                    if (_lastFocus != MouseOverControl)
                    {
                        _lastFocus?.OnFocusLost();
                        MouseOverControl.OnFocusEnter();
                        _lastFocus = MouseOverControl;
                    }
                }

                MakeTopMostGump(MouseOverControl);
                MouseOverControl.InvokeMouseDown(Mouse.Position, button);

                if (MouseOverControl.AcceptKeyboardInput)
                {
                    _keyboardFocusControl = MouseOverControl;
                }

                _mouseDownControls[(int) button] = MouseOverControl;
            }
            else
            {
                foreach (Gump s in Gumps)
                {
                    if (s.IsModal && s.ModalClickOutsideAreaClosesThisControl)
                    {
                        s.Dispose();
                        Mouse.CancelDoubleClick = true;
                    }
                }
            }

            if (PopupMenu != null && !PopupMenu.Bounds.Contains(Mouse.Position.X, Mouse.Position.Y))
            {
                ShowGamePopup(null);
            }
        }

        public static void OnMouseButtonUp(MouseButtonType button)
        {
            EndDragControl(Mouse.Position);
            HandleMouseInput();

            int index = (int) button;

            if (MouseOverControl != null)
            {
                if (_mouseDownControls[index] != null && MouseOverControl == _mouseDownControls[index] || Client.Game.UO.GameCursor.ItemHold.Enabled)
                {
                    MouseOverControl.InvokeMouseUp(Mouse.Position, button);
                }
                else if (_mouseDownControls[index] != null && MouseOverControl != _mouseDownControls[index])
                {
                    if (!_mouseDownControls[index].IsDisposed)
                    {
                        _mouseDownControls[index].InvokeMouseUp(Mouse.Position, button);
                    }
                }
            }
            else if (_mouseDownControls[index] != null && !_mouseDownControls[index].IsDisposed)
            {
                _mouseDownControls[index].InvokeMouseUp(Mouse.Position, button);
            }

            if (button == MouseButtonType.Right)
            {
                var mouseDownControl = _mouseDownControls[index];
                // only attempt to close the gump if the mouse is still on the gump when right click mouse up occurs
                if(mouseDownControl != null && MouseOverControl == mouseDownControl)
                {
                    mouseDownControl.InvokeMouseCloseGumpWithRClick();
                }
            }

            _mouseDownControls[index] = null;
        }

        public static bool OnMouseDoubleClick(MouseButtonType button)
        {
            HandleMouseInput();

            if (MouseOverControl != null)
            {
                if (MouseOverControl.InvokeMouseDoubleClick(Mouse.Position, button))
                {
                    if (button == MouseButtonType.Left)
                    {
                        Client.Game.UO.World.DelayedObjectClickManager.Clear();
                    }

                    return true;
                }
            }

            return false;
        }

        public static void OnMouseWheel(bool isup)
        {
            if (MouseOverControl != null && MouseOverControl.AcceptMouseInput)
            {
                MouseOverControl.InvokeMouseWheel(isup ? MouseEventType.WheelScrollUp : MouseEventType.WheelScrollDown);
            }
        }

        public static Control LastControlMouseDown(MouseButtonType button)
        {
            return _mouseDownControls[(int) button];
        }

        public static void SavePosition(uint serverSerial, Point point)
        {
            _gumpPositionCache[serverSerial] = point;
        }

        public static bool RemovePosition(uint serverSerial)
        {
            return _gumpPositionCache.Remove(serverSerial);
        }

        public static bool GetGumpCachePosition(uint id, out Point pos)
        {
            return _gumpPositionCache.TryGetValue(id, out pos);
        }

        public static void ShowContextMenu(ContextMenuShowMenu menu)
        {
            ContextMenu?.Dispose();

            ContextMenu = menu;

            if (ContextMenu == null || menu.IsDisposed)
            {
                return;
            }

            Add(ContextMenu);
        }

        public static T GetGump<T>(uint? serial = null) where T : Control
        {
            if (serial.HasValue)
            {
                for (LinkedListNode<Gump> last = Gumps.Last; last != null; last = last.Previous)
                {
                    Control c = last.Value;

                    if (!c.IsDisposed && c.LocalSerial == serial.Value && c is T t)
                    {
                        return t;
                    }
                }
            }
            else
            {
                for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
                {
                    Control c = first.Value;

                    if (!c.IsDisposed && c is T t)
                    {
                        return t;
                    }
                }
            }

            return null;
        }

        public static Gump GetGump(uint serial)
        {
            for (LinkedListNode<Gump> last = Gumps.Last; last != null; last = last.Previous)
            {
                Control c = last.Value;

                if (!c.IsDisposed && c.LocalSerial == serial)
                {
                    return c as Gump;
                }
            }

            return null;
        }

        public static TradingGump GetTradingGump(uint serial)
        {
            for (LinkedListNode<Gump> g = Gumps.Last; g != null; g = g.Previous)
            {
                if (g.Value != null && !g.Value.IsDisposed && g.Value is TradingGump trading && (trading.ID1 == serial || trading.ID2 == serial || trading.LocalSerial == serial))
                {
                    return trading;
                }
            }

            return null;
        }

        public static void Update()
        {
            SortControlsByInfo();

            LinkedListNode<Gump> first = Gumps.First;

            while (first != null)
            {
                LinkedListNode<Gump> next = first.Next;

                Control g = first.Value;

                using (new GUO.Input.Touch.GumpPresentation.MouseScope(g))
                    g.Update();

                if (g.IsDisposed)
                {
                    Gumps.Remove(first);
                }

                first = next;
            }

            HandleKeyboardInput();
            HandleMouseInput();
        }

        public static void Draw(UltimaBatcher2D batcher)
        {
            _renderLists.Clear();

            SortControlsByInfo();

            batcher.Begin();
            batcher.SetStencil(DepthStencilState.Default);

            float layerDepth = -10000;

            for (LinkedListNode<Gump> last = Gumps.Last; last != null; last = last.Previous)
            {
                Gump g = last.Value;
                layerDepth+=10;
                GUO.Input.Touch.GumpPresentation.Queue(g, _renderLists, ref layerDepth);
            }

            Profiler.EnterContext(Profiler.ProfilerContext.RENDER_FRAME_UI);

            // PORT DEVIATION (GUO): gump relief lit by the pointer light. The UI
            // pass draws with its own material (uo_hue), so these uniforms stay
            // set for the frame's rasterisation; pushing them onto the shared
            // world material and resetting ui_gump_pass after the draw made the
            // relief invisible, because the material value at rasterisation time
            // was the reset one.
            Profile uiProfile = ProfileManager.CurrentProfile;
            bool cursorLight = uiProfile?.CursorLight == true;
            float relief = System.Math.Clamp(uiProfile?.GumpRelief ?? 60, 0, 100) * 0.01f;
            float strength = cursorLight && relief > 0.001f ? 0.55f : 0f;
            Point pointer = Mouse.Position;
            // PORT DEVIATION (GUO): Mouse.Position can stay (0,0) in a window
            // launched without focus (the scripted default), which pinned the
            // gump-relief light to the top-left corner and made the slider look
            // dead. Fall back to Godot's live pointer when the cached one is
            // unset.
            if (pointer.X == 0 && pointer.Y == 0)
            {
                Godot.Vector2 live = Client.Game.GetViewport().GetMousePosition();
                if (live.X != 0f || live.Y != 0f)
                {
                    pointer = new Point((int)live.X, (int)live.Y);
                }
            }
            batcher.BeginGumpPass();
            try
            {
                batcher.SetGumpUniform("ui_cursor", new Vector2(pointer.X, pointer.Y));
                batcher.SetGumpUniform("ui_cursor_strength", strength);
                batcher.SetGumpUniform("ui_cursor_radius", 260f);
                batcher.SetGumpUniform("gump_relief", relief);
                batcher.SetGumpUniform("ui_gump_pass", 1f);
                LogGumpRelief(relief, cursorLight, strength, pointer, batcher.GumpMaterialPath);
                _renderLists.DrawRenderLists(batcher, sbyte.MaxValue);
            }
            finally
            {
                batcher.EndGumpPass();
            }

            Profiler.ExitContext(Profiler.ProfilerContext.RENDER_FRAME_UI);

            batcher.SetStencil(null);
            batcher.End();
        }

        // PORT DEVIATION (GUO): a second set of lists for the second screen;
        // see DrawGumpsWhere.
        private static readonly RenderLists _secondRenderLists = new();

        /// <summary>
        /// PORT DEVIATION (GUO): draw the gumps <paramref name="where"/>
        /// picks, in the order <see cref="Draw"/> just sorted them, into
        /// whatever target the batcher points at now. The second screen
        /// (GUO.Platform.Android.DualScreen) shows only the gumps that sit on
        /// it through a shifted transform; a gump left on the main screen
        /// that is wider than it (the top bar) must not spill over. The
        /// lists are built again from the same gumps, nothing is sorted
        /// twice and the main screen's lists are untouched.
        /// </summary>
        public static void DrawGumpsWhere(UltimaBatcher2D batcher, System.Func<Gump, bool> where)
        {
            _secondRenderLists.Clear();

            float layerDepth = -10000;

            for (LinkedListNode<Gump> last = Gumps.Last; last != null; last = last.Previous)
            {
                Gump g = last.Value;
                layerDepth += 10;

                if (!g.IsDisposed && where(g))
                {
                    GUO.Input.Touch.GumpPresentation.Queue(g, _secondRenderLists, ref layerDepth);
                }
            }

            batcher.SetStencil(DepthStencilState.Default);
            // The second screen's gumps also get the pointer relief; the pass
            // opens its own material just as the main UI draw does.
            Profile uiProfile = ProfileManager.CurrentProfile;
            bool cursorLight = uiProfile?.CursorLight == true;
            float relief = System.Math.Clamp(uiProfile?.GumpRelief ?? 60, 0, 100) * 0.01f;
            float strength = cursorLight && relief > 0.001f ? 0.55f : 0f;
            Point pointer = Mouse.Position;
            // PORT DEVIATION (GUO): Mouse.Position can stay (0,0) in a window
            // launched without focus (the scripted default), which pinned the
            // gump-relief light to the top-left corner and made the slider look
            // dead. Fall back to Godot's live pointer when the cached one is
            // unset.
            if (pointer.X == 0 && pointer.Y == 0)
            {
                Godot.Vector2 live = Client.Game.GetViewport().GetMousePosition();
                if (live.X != 0f || live.Y != 0f)
                {
                    pointer = new Point((int)live.X, (int)live.Y);
                }
            }
            batcher.BeginGumpPass();
            try
            {
                batcher.SetGumpUniform("ui_cursor", new Vector2(pointer.X, pointer.Y));
                batcher.SetGumpUniform("ui_cursor_strength", strength);
                batcher.SetGumpUniform("ui_cursor_radius", 260f);
                batcher.SetGumpUniform("gump_relief", relief);
                batcher.SetGumpUniform("ui_gump_pass", 1f);
                LogGumpRelief(relief, cursorLight, strength, pointer, batcher.GumpMaterialPath);
                _secondRenderLists.DrawRenderLists(batcher, sbyte.MaxValue);
            }
            finally
            {
                batcher.EndGumpPass();
            }

            batcher.SetStencil(null);
        }

        // PORT DEVIATION (GUO): change-only relief diagnostic. One line when the
        // slider, the cursor flag, the strength or the material changes, so the
        // log shows whether the shader's three inputs are actually supplied.
        private static string _lastGumpRelief = string.Empty;
        private static void LogGumpRelief(float relief, bool cursorLight, float strength,
            Point pointer, string material)
        {
            string signature = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{relief:0.000}|{cursorLight}|{strength:0.000}|{material}");
            if (signature == _lastGumpRelief) return;
            _lastGumpRelief = signature;
            Godot.GD.Print(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[gump-relief] value={relief:0.00} cursor={cursorLight} ui_pass=1 strength={strength:0.00} " +
                $"radius=260 material={material} pointer={pointer.X},{pointer.Y}"));
        }

        public static void Add(Gump gump, bool front = true)
        {
            // PORT DEVIATION (GUO): on touch, a gump with a Modern view
            // (ADR-0024) opens as that instead; the classic one is not added.
            // The desktop never has one chosen, so this is false there.
            if (GUO.Input.Touch.Modern.ModernGumps.TryOpenInstead(gump))
            {
                GUO.Input.Touch.Modern.ModernGumps.DisposeReplaced(gump);

                return;
            }

            if (!gump.IsDisposed)
            {
                if (front)
                {
                    Gumps.AddFirst(gump);
                }
                else
                {
                    Gumps.AddLast(gump);
                }

                _needSort = Gumps.Count > 1;
            }
        }

        public static void Clear()
        {
            foreach (Gump s in Gumps)
            {
                s.Dispose();
            }
        }


        private static void HandleKeyboardInput()
        {
            if (_keyboardFocusControl != null && _keyboardFocusControl.IsDisposed)
            {
                _keyboardFocusControl = null;
            }

            if (_keyboardFocusControl == null)
            {
                if (SystemChat != null && !SystemChat.IsDisposed)
                {
                    _keyboardFocusControl = SystemChat.TextBoxControl;
                    _keyboardFocusControl.OnFocusEnter();
                }
                else
                {
                    for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
                    {
                        Control c = first.Value;

                        if (!c.IsDisposed && c.IsVisible && c.IsEnabled)
                        {
                            _keyboardFocusControl = c.GetFirstControlAcceptKeyboardInput();

                            if (_keyboardFocusControl != null)
                            {
                                _keyboardFocusControl.OnFocusEnter();

                                break;
                            }
                        }
                    }
                }
            }
        }

        private static void HandleMouseInput()
        {
            Control gump = GetMouseOverControl(Mouse.Position);

            if (MouseOverControl != null && gump != MouseOverControl)
            {
                MouseOverControl.InvokeMouseExit(Mouse.Position);

                if (MouseOverControl.RootParent != null)
                {
                    if (gump == null || gump.RootParent != MouseOverControl.RootParent)
                    {
                        MouseOverControl.RootParent.InvokeMouseExit(Mouse.Position);
                    }
                }
            }

            if (gump != null)
            {
                if (gump != MouseOverControl)
                {
                    gump.InvokeMouseEnter(Mouse.Position);

                    if (gump.RootParent != null)
                    {
                        if (MouseOverControl == null || gump.RootParent != MouseOverControl.RootParent)
                        {
                            gump.RootParent.InvokeMouseEnter(Mouse.Position);
                        }
                    }
                }

                gump.InvokeMouseOver(Mouse.Position);
            }

            MouseOverControl = gump;

            //for (int i = 0; i < (int) MouseButtonType.Size; i++)
            //{
            //    if (_mouseDownControls[i] != null && _mouseDownControls[i] != gump)
            //    {
            //        _mouseDownControls[i].InvokeMouseOver(Mouse.Position);
            //    }
            //}
        }

        private static Control GetMouseOverControl(Point position)
        {
            if (_isDraggingControl)
            {
                return DraggingControl;
            }

            Control control = null;

            IsModalOpen = IsModalControlOpen();

            for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
            {
                Control c = first.Value;

                if (IsModalOpen && !c.IsModal || !c.IsVisible || !c.IsEnabled)
                {
                    continue;
                }

                c.HitTest(position, ref control);

                if (control != null)
                {
                    return control;
                }
            }

            return null;
        }

        /// <summary>
        ///     Returns all controls which are part of a Gump from the provided list,
        ///     as long as they are below the current mouse cursor position.
        ///     
        ///     Never returns null, but an empty enumerable instead.
        /// </summary>
        /// <param name="allowedGumps">Gumps for which hovered controls should be returned</param>
        /// <returns>Read-only enumerable with the desired controls.</returns>
        public static IEnumerable<Control> GetAllMouseOverControlsOfType<T>() where T : Control
        {
            List<Control> results = new List<Control>();

            Point position = Mouse.Position;

            Control control = null;

            IsModalOpen = IsModalControlOpen();

            for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
            {
                Control c = first.Value;

                if (IsModalOpen && !c.IsModal || !c.IsVisible || !c.IsEnabled || c is not T)
                {
                    continue;
                }

                c.HitTest(position, ref control);

                if (control != null)
                {
                    results.Add(control);
                }
            }

            return results.AsReadOnly();
        }



        public static void MakeTopMostGump(Control control)
        {
            Gump gump = control as Gump;
            if (gump == null && control?.RootParent is Gump)
            {
                gump = control.RootParent as Gump;
            }

            if (gump != null)
            {
                for (LinkedListNode<Gump> start = Gumps.First; start != null; start = start.Next)
                {
                    if (start.Value == gump)
                    {
                        if (gump.LayerOrder == UILayer.Under)
                        {
                            if (start != Gumps.Last)
                            {
                                Gumps.Remove(gump);
                                Gumps.AddBefore(Gumps.Last, start);
                            }
                        }
                        else
                        {
                            Gumps.Remove(gump);
                            Gumps.AddFirst(start);
                        }

                        break;
                    }
                }

                _needSort = Gumps.Count > 1;
            }
        }

        private static void SortControlsByInfo()
        {
            if (_needSort)
            {
                for (LinkedListNode<Gump> el = Gumps.First; el != null; el = el.Next)
                {
                    Gump c = el.Value;

                    if (c.LayerOrder == UILayer.Default)
                    {
                        continue;
                    }

                    if (c.LayerOrder == UILayer.Under)
                    {
                        for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
                        {
                            if (first.Value == c)
                            {
                                if (c != Gumps.Last.Value)
                                {
                                    Gumps.Remove(first);
                                    Gumps.AddBefore(Gumps.Last, first);
                                }
                            }
                        }
                    }
                    else if (c.LayerOrder == UILayer.Over)
                    {
                        for (LinkedListNode<Gump> first = Gumps.First; first != null; first = first.Next)
                        {
                            if (first.Value == c)
                            {
                                Gumps.Remove(first);
                                Gumps.AddFirst(c);
                            }
                        }
                    }
                }

                _needSort = false;
            }
        }

        public static void AttemptDragControl(Control control, bool attemptAlwaysSuccessful = false)
        {
            if ((_isDraggingControl && !attemptAlwaysSuccessful) || Client.Game.UO.GameCursor.ItemHold.Enabled && !Client.Game.UO.GameCursor.ItemHold.IsFixedPosition)
            {
                return;
            }

            Control dragTarget = control;

            if (!dragTarget.CanMove)
            {
                return;
            }

            while (dragTarget.Parent != null)
            {
                dragTarget = dragTarget.Parent;
            }

            if (dragTarget.CanMove)
            {
                if (attemptAlwaysSuccessful || !_isDraggingControl)
                {
                    DraggingControl = dragTarget;
                    _dragOrigin = Mouse.LClickPosition;

                     for (int i = 0; i < (int) MouseButtonType.Size; i++)
                     {
                        _mouseDownControls[i] = null;
                     }
                }

                Point delta = Mouse.Position - _dragOrigin;

                if (attemptAlwaysSuccessful || delta != Point.Zero)
                {
                    _isDraggingControl = true;
                    dragTarget.InvokeDragBegin(delta);
                }
            }
        }

        private static void DoDragControl()
        {
            if (DraggingControl == null)
            {
                return;
            }

            Point delta = Mouse.Position - _dragOrigin;

            if (!GUO.Input.Touch.GumpPresentation.MoveDragged(DraggingControl as Gump, _dragOrigin, Mouse.Position))
            {
                DraggingControl.X += delta.X;
                DraggingControl.Y += delta.Y;
            }
            DraggingControl.InvokeMove(delta.X, delta.Y);
            _dragOrigin = Mouse.Position;
        }

        private static void EndDragControl(Point mousePosition)
        {
            if (_isDraggingControl)
            {
                DoDragControl();
            }

            DraggingControl?.InvokeDragEnd(mousePosition);
            DraggingControl = null;
            _isDraggingControl = false;
        }
    }
}
