using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace RemoteTalk
{
    public sealed class RemoteDiagramControl : Control
    {
        private readonly Image _remoteImage;
        private readonly KeyBridge _bridge;
        private readonly ToolTip _toolTip;
        private RemoteButton _selectedButton = RemoteButton.Back;
        private RemoteButton? _hoveredButton = null;

        public event Action<RemoteButton> ButtonSelected;

        public RemoteDiagramControl(KeyBridge bridge)
        {
            _bridge = bridge;
            _remoteImage = EmbeddedResources.LoadImage("RemoteControl.jpeg");
            _toolTip = new ToolTip();
            _toolTip.InitialDelay = 300;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);

            BackColor = Color.White;
            Cursor = Cursors.Default;
            Size = new Size(390, 390);
        }

        public RemoteButton SelectedButton
        {
            get { return _selectedButton; }
            set
            {
                if (_selectedButton != value)
                {
                    _selectedButton = value;
                    Invalidate();
                }
            }
        }

        private RectangleF GetCanvasRect()
        {
            // Match macOS SwiftUI GeometryReader (390x390 square frame with aspect-fit image inside).
            float side = Math.Min(Width, Height);
            float x = (Width - side) / 2f;
            float y = (Height - side) / 2f;
            return new RectangleF(x, y, side, side);
        }

        private float GetScale(RectangleF canvas)
        {
            return canvas.Width / 390f;
        }

        private PointF GetMarkerCenter(RemoteButtonInfo info, RectangleF canvas)
        {
            return new PointF(
                canvas.X + canvas.Width * info.X,
                canvas.Y + canvas.Height * info.Y);
        }

        private RectangleF GetSideLabelRect(RemoteButtonInfo info, RectangleF canvas, float scale)
        {
            float cx = canvas.X + canvas.Width * 0.865f;
            float cy = canvas.Y + canvas.Height * info.Y;
            float w = 68f * scale;
            float h = 25f * scale;
            return new RectangleF(cx - w / 2f, cy - h / 2f, w, h);
        }

        private RemoteButton? HitTest(Point pt)
        {
            RectangleF canvas = GetCanvasRect();
            float scale = GetScale(canvas);
            RemoteButtonInfo[] all = RemoteButtonInfo.All;

            // Check side labels first.
            for (int i = 0; i < all.Length; i++)
            {
                RemoteButtonInfo info = all[i];
                if (info.IsSideButton)
                {
                    if (GetSideLabelRect(info, canvas, scale).Contains(pt))
                    {
                        return info.Button;
                    }
                }
            }

            // Check button markers (closest wins when hit targets touch).
            RemoteButton? best = null;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < all.Length; i++)
            {
                RemoteButtonInfo info = all[i];
                PointF center = GetMarkerCenter(info, canvas);
                float hitHalf = (info.HitTargetSize * scale) / 2f;
                RectangleF hitRect = new RectangleF(center.X - hitHalf, center.Y - hitHalf, hitHalf * 2f, hitHalf * 2f);
                if (hitRect.Contains(pt))
                {
                    float dx = pt.X - center.X;
                    float dy = pt.Y - center.Y;
                    float distSq = dx * dx + dy * dy;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        best = info.Button;
                    }
                }
            }
            return best;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            RemoteButton? hit = HitTest(e.Location);
            if (hit != _hoveredButton)
            {
                _hoveredButton = hit;
                Cursor = hit.HasValue ? Cursors.Hand : Cursors.Default;
                if (hit.HasValue)
                {
                    RemoteButtonInfo info = RemoteButtonInfo.Get(hit.Value);
                    RemoteAction act = _bridge != null ? _bridge.GetAction(hit.Value) : null;
                    string tip = info.Title + (act != null ? " — " + act.Summary() : "");
                    _toolTip.SetToolTip(this, tip);
                }
                else
                {
                    _toolTip.SetToolTip(this, "");
                }
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredButton.HasValue)
            {
                _hoveredButton = null;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }
            RemoteButton? hit = HitTest(e.Location);
            if (hit.HasValue)
            {
                _selectedButton = hit.Value;
                Invalidate();
                Action<RemoteButton> handler = ButtonSelected;
                if (handler != null)
                {
                    handler(hit.Value);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            RectangleF canvas = GetCanvasRect();
            float scale = GetScale(canvas);

            // Draw aspect-fitted remote photo inside the square canvas.
            if (_remoteImage != null)
            {
                float imgRatio = (float)_remoteImage.Width / (float)_remoteImage.Height;
                float drawW = canvas.Width;
                float drawH = canvas.Height;
                if (imgRatio > 1f)
                {
                    drawH = canvas.Width / imgRatio;
                }
                else
                {
                    drawW = canvas.Height * imgRatio;
                }
                float drawX = canvas.X + (canvas.Width - drawW) / 2f;
                float drawY = canvas.Y + (canvas.Height - drawH) / 2f;
                g.DrawImage(_remoteImage, drawX, drawY, drawW, drawH);
            }

            RemoteButtonInfo[] all = RemoteButtonInfo.All;

            // 1. Draw side connectors behind markers.
            for (int i = 0; i < all.Length; i++)
            {
                RemoteButtonInfo info = all[i];
                if (info.IsSideButton)
                {
                    DrawSideConnector(g, info, canvas, scale);
                }
            }

            // 2. Draw all button markers.
            for (int i = 0; i < all.Length; i++)
            {
                DrawMarker(g, all[i], canvas, scale);
            }

            // 3. Draw side capsule labels.
            for (int i = 0; i < all.Length; i++)
            {
                RemoteButtonInfo info = all[i];
                if (info.IsSideButton)
                {
                    DrawSideLabel(g, info, canvas, scale);
                }
            }
        }

        private Color GetButtonStrokeColor(RemoteButtonInfo info, bool selected, bool configured, bool hovered, bool pressed)
        {
            if (pressed) return Color.FromArgb(22, 163, 74);   // Green
            if (selected) return Color.FromArgb(37, 99, 235);  // Blue
            if (configured) return Color.FromArgb(234, 88, 12);// Orange
            if (hovered) return Color.FromArgb(6, 182, 212);   // Cyan
            if (!info.SupportsHidPreset) return Color.FromArgb(140, 120, 126, 138); // Gray dashed
            return Color.FromArgb(110, 37, 99, 235);           // Soft blue
        }

        private Color GetButtonFillColor(bool selected, bool configured, bool hovered, bool pressed)
        {
            if (pressed) return Color.FromArgb(85, 34, 197, 94);
            if (selected) return Color.FromArgb(52, 37, 99, 235);
            if (configured) return Color.FromArgb(44, 249, 115, 22);
            if (hovered) return Color.FromArgb(34, 37, 99, 235);
            return Color.FromArgb(26, 255, 255, 255);
        }

        private void GetButtonStates(RemoteButton button, out bool selected, out bool configured, out bool hovered, out bool pressed)
        {
            selected = (_selectedButton == button);
            configured = (_bridge != null && _bridge.GetAction(button).Kind != RemoteActionKind.Passthrough);
            hovered = (_hoveredButton.HasValue && _hoveredButton.Value == button);
            pressed = (_bridge != null && _bridge.IsButtonPressed(button));
        }

        private void DrawSideConnector(Graphics g, RemoteButtonInfo info, RectangleF canvas, float scale)
        {
            bool selected, configured, hovered, pressed;
            GetButtonStates(info.Button, out selected, out configured, out hovered, out pressed);

            PointF anchor = GetMarkerCenter(info, canvas);
            PointF elbow = new PointF(canvas.X + canvas.Width * 0.755f, anchor.Y);
            PointF labelCenter = new PointF(canvas.X + canvas.Width * 0.865f, anchor.Y);

            Color lineColor = GetButtonStrokeColor(info, selected, configured, hovered, pressed);
            using (Pen pen = new Pen(lineColor, (selected || pressed ? 2.0f : 1.3f) * scale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLine(pen, anchor, elbow);
                g.DrawLine(pen, elbow, labelCenter);
            }

            float dotR = 2.6f * scale;
            using (SolidBrush brush = new SolidBrush(lineColor))
            {
                g.FillEllipse(brush, anchor.X - dotR, anchor.Y - dotR, dotR * 2f, dotR * 2f);
            }
        }

        private void DrawMarker(Graphics g, RemoteButtonInfo info, RectangleF canvas, float scale)
        {
            bool selected, configured, hovered, pressed;
            GetButtonStates(info.Button, out selected, out configured, out hovered, out pressed);

            PointF center = GetMarkerCenter(info, canvas);
            float w = info.MarkerSize * scale;
            float h = (info.IsSideButton ? 34f : info.MarkerSize) * scale;
            RectangleF rect = new RectangleF(center.X - w / 2f, center.Y - h / 2f, w, h);
            float radius = (info.IsSideButton ? 11f : info.MarkerSize / 2f) * scale;

            Color stroke = GetButtonStrokeColor(info, selected, configured, hovered, pressed);
            Color fill = GetButtonFillColor(selected, configured, hovered, pressed);

            using (GraphicsPath path = CreateRoundedRect(rect, radius))
            {
                if (pressed)
                {
                    RectangleF glow = RectangleF.Inflate(rect, 3f * scale, 3f * scale);
                    using (GraphicsPath glowPath = CreateRoundedRect(glow, radius + 3f * scale))
                    using (Pen glowPen = new Pen(Color.FromArgb(110, 34, 197, 94), 3f * scale))
                    {
                        g.DrawPath(glowPen, glowPath);
                    }
                }

                using (SolidBrush brush = new SolidBrush(fill))
                {
                    g.FillPath(brush, path);
                }

                float penWidth = (selected || pressed ? 2.4f : configured ? 1.8f : 1.25f) * scale;
                using (Pen pen = new Pen(stroke, penWidth))
                {
                    if (!info.SupportsHidPreset && !selected && !configured && !pressed)
                    {
                        pen.DashPattern = new float[] { 2.5f, 2f };
                    }
                    g.DrawPath(pen, path);
                }
            }

            if (info.IsSideButton)
            {
                string sym = info.Button == RemoteButton.VolumeUp ? "+" : "−";
                Color symColor = pressed ? Color.FromArgb(22, 163, 74)
                    : selected ? Color.FromArgb(37, 99, 235)
                    : configured ? Color.FromArgb(234, 88, 12)
                    : Color.FromArgb(100, 116, 139);
                using (Font f = new Font("Segoe UI", 11f * scale, FontStyle.Bold))
                using (SolidBrush b = new SolidBrush(symColor))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(sym, f, b, rect, sf);
                }
            }
        }

        private void DrawSideLabel(Graphics g, RemoteButtonInfo info, RectangleF canvas, float scale)
        {
            bool selected, configured, hovered, pressed;
            GetButtonStates(info.Button, out selected, out configured, out hovered, out pressed);

            RectangleF rect = GetSideLabelRect(info, canvas, scale);
            float radius = rect.Height / 2f;

            Color stroke = GetButtonStrokeColor(info, selected, configured, hovered, pressed);
            Color fill = pressed ? Color.FromArgb(220, 252, 231)
                : selected ? Color.FromArgb(235, 219, 234, 254)
                : Color.FromArgb(240, 255, 255, 255);
            Color textColor = pressed ? Color.FromArgb(22, 163, 74)
                : selected ? Color.FromArgb(37, 99, 235)
                : configured ? Color.FromArgb(234, 88, 12)
                : Color.FromArgb(71, 85, 105);

            using (GraphicsPath path = CreateRoundedRect(rect, radius))
            {
                using (SolidBrush brush = new SolidBrush(fill))
                {
                    g.FillPath(brush, path);
                }
                using (Pen pen = new Pen(stroke, (selected || pressed ? 1.6f : 1.0f) * scale))
                {
                    g.DrawPath(pen, path);
                }
            }

            string text = info.Button == RemoteButton.VolumeUp ? "音量 +" : "音量 −";
            using (Font f = new Font("Microsoft YaHei UI", 8.2f * scale, FontStyle.Bold))
            using (SolidBrush b = new SolidBrush(textColor))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(text, f, b, rect, sf);
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            GraphicsPath path = new GraphicsPath();
            if (d <= 0.1f)
            {
                path.AddRectangle(bounds);
                return path;
            }
            if (d > bounds.Width) d = bounds.Width;
            if (d > bounds.Height) d = bounds.Height;
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_remoteImage != null)
                {
                    _remoteImage.Dispose();
                }
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
