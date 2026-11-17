namespace Panasonic_CNC_Interpolation
{
    partial class MainForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
                components.Dispose();
            base.Dispose(disposing);
        }

        #region Windows 窗体设计器生成的代码

        /// <summary>
        /// 界面由 Ui/MainForm.Layout.cs 的 BuildUi() 以卡片式布局构建。
        /// 本文件只保留绑定字段与入口，旧绝对坐标布局已退场。
        /// </summary>
        private void InitializeComponent()
        {
            this.SuspendLayout();
            this.BuildUi();
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        #endregion

        private System.Windows.Forms.Label lblMode;
        private System.Windows.Forms.Button btnConnect;
        private System.Windows.Forms.Button btnDisconnect;
        private System.Windows.Forms.Label lblStatus;
        private System.Windows.Forms.Label lblAxisCount;

        private System.Windows.Forms.DataGridView gridAxes;

        private System.Windows.Forms.TextBox txtGcode;
        private System.Windows.Forms.Button btnPresetRect;
        private System.Windows.Forms.Button btnPresetCircle;
        private System.Windows.Forms.Button btnPresetRoundRect;
        private System.Windows.Forms.Button btnPresetStar;

        private System.Windows.Forms.NumericUpDown numFeed;
        private System.Windows.Forms.NumericUpDown numAccel;
        private System.Windows.Forms.NumericUpDown numJerk;
        private System.Windows.Forms.NumericUpDown numPulsesPerMm;
        private System.Windows.Forms.CheckBox chkManualPulses;
        private System.Windows.Forms.NumericUpDown numJunctionDev;
        private System.Windows.Forms.RadioButton rbTrapezoid;
        private System.Windows.Forms.RadioButton rbSCurve;

        private System.Windows.Forms.Panel pnlPreview;

        private System.Windows.Forms.Panel grpControl;
        private System.Windows.Forms.Button btnEnable;
        private System.Windows.Forms.Button btnDisable;
        private System.Windows.Forms.Button btnFaultReset;
        private System.Windows.Forms.Button btnSetOrigin;
        private System.Windows.Forms.Button btnRun;
        private System.Windows.Forms.Button btnPause;
        private System.Windows.Forms.Button btnStop;
        private System.Windows.Forms.Label lblProgress;

        private System.Windows.Forms.Panel pnlAlarmBanner;
        private System.Windows.Forms.Label lblAlarmBanner;
        private System.Windows.Forms.Label lblAlarmCount;
        private System.Windows.Forms.Button btnAlarmAck;
        private System.Windows.Forms.DataGridView gridAlarms;

        private System.Windows.Forms.RichTextBox txtLog;
    }
}
