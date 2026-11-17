using System;
using System.Drawing;
using System.Windows.Forms;
using FurutaPendulum.Control;

namespace FurutaPendulum.Ui
{
    /// <summary>
    /// 内环 φ 的三增益对话框（Kpφ / Kiφ / Kdφ）。外环 Ka / Kad / Kai 是主界面「PID 参数」卡的唯一来源，
    /// 这里不重复、不覆盖；公共项（微分低通 / 输出限幅 / 积分限幅 / 死区）保持控制层现值。
    /// </summary>
    internal sealed class PidTuningDialog : Form
    {
        private readonly PidGains _source;
        private NumericUpDown _kpPhiBox;
        private NumericUpDown _kiPhiBox;
        private NumericUpDown _kdPhiBox;
        private Label _errorLabel;

        public PidTuningDialog(PidGains gains)
        {
            _source = gains;

            Text = "内环 PID（φ）调参";
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            BackColor = UiStyles.FormBack;
            ClientSize = new Size(520, 208);

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(12, 10, 12, 8),
                BackColor = UiStyles.FormBack
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
            Controls.Add(root);

            TableLayoutPanel fields = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            for (int i = 0; i < 3; i++)
                fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
            fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            _kpPhiBox = MakeBox(gains.KpPhi, "numPidKpPhi");
            _kiPhiBox = MakeBox(gains.KiPhi, "numPidKiPhi");
            _kdPhiBox = MakeBox(gains.KdPhi, "numPidKdPhi");

            fields.Controls.Add(UiStyles.MakeLabeledField("内环 Kpφ（关节角）", _kpPhiBox), 0, 0);
            fields.Controls.Add(UiStyles.MakeLabeledField("内环 Kiφ（关节角积分）", _kiPhiBox), 1, 0);
            fields.Controls.Add(UiStyles.MakeLabeledField("内环 Kdφ（关节角速度）", _kdPhiBox), 2, 0);
            root.Controls.Add(fields, 0, 0);

            _errorLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "",
                Font = UiStyles.UiFont(8.5f),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoEllipsis = false,
                BackColor = Color.Transparent,
                Margin = new Padding(4, 6, 4, 0)
            };
            root.Controls.Add(_errorLabel, 0, 1);

            TableLayoutPanel buttons = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Button ok = UiStyles.MakePrimaryButton("确定", OkClicked, 9f);
            ok.AccessibleName = "btnPidOk";
            ok.Margin = new Padding(80, 4, 8, 2);
            Button cancel = UiStyles.MakeButton("取消", Color.Empty, CancelClicked, Color.Empty, 8.5f);
            cancel.AccessibleName = "btnPidCancel";
            cancel.Margin = new Padding(8, 4, 80, 2);
            buttons.Controls.Add(ok, 0, 0);
            buttons.Controls.Add(cancel, 1, 0);
            root.Controls.Add(buttons, 0, 2);
        }

        private static NumericUpDown MakeBox(double value, string accessibleName)
        {
            // 5 位小数：Kdφ 默认 0.0009，3 位小数会把框里的值四舍五入成 0.001，
            // 点「确定」就按 0.001 写回（内环极点模从 0.902 升到 0.946，裕量被吃掉）。
            NumericUpDown box = UiStyles.MakeNumber((decimal)value, 0m, 10000m, 5);
            box.AccessibleName = accessibleName;
            return box;
        }

        /// <summary>取三增益并校验；外环与公共项沿用构造时传入的 PidGains（不被对话框清零）。</summary>
        public bool TryGetGains(out PidGains gains, out string error)
        {
            gains = _source;
            gains.KpPhi = (double)_kpPhiBox.Value;
            gains.KiPhi = (double)_kiPhiBox.Value;
            gains.KdPhi = (double)_kdPhiBox.Value;
            return gains.IsValid(out error);
        }

        private void OkClicked(object sender, EventArgs e)
        {
            PidGains gains;
            string error;
            if (!TryGetGains(out gains, out error))
            {
                _errorLabel.ForeColor = UiStyles.AlarmColor;
                _errorLabel.Text = "参数无效：" + error;
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        }

        private void CancelClicked(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }
}
