namespace Panasonic_ConveyorSync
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

        private Panasonic_ConveyorSync.Ui.CardPanel grpMaster;
        private System.Windows.Forms.RadioButton rbVirtual;
        private System.Windows.Forms.RadioButton rbEncoder;
        private System.Windows.Forms.ComboBox cboEncoderAxis;
        private System.Windows.Forms.NumericUpDown numMasterSpeed;
        private System.Windows.Forms.Button btnSyncStart;
        private System.Windows.Forms.Button btnSyncStop;
        private System.Windows.Forms.Button btnMasterJogRev;
        private System.Windows.Forms.Button btnMasterJogFwd;
        private System.Windows.Forms.Label lblMasterPos;

        private System.Windows.Forms.DataGridView gridAxes;

        private Panasonic_ConveyorSync.Ui.CardPanel grpTrack;
        private System.Windows.Forms.DataGridView gridProducts;
        private System.Windows.Forms.Button btnInjectProduct;
        private System.Windows.Forms.Button btnArmProbe;
        private System.Windows.Forms.Button btnClearProducts;
        private System.Windows.Forms.NumericUpDown numZoneFrom;
        private System.Windows.Forms.NumericUpDown numZoneTo;
        private System.Windows.Forms.ComboBox cboPickAxis;
        private System.Windows.Forms.CheckBox chkDemo;
        private System.Windows.Forms.NumericUpDown numDemoInterval;
        private System.Windows.Forms.ComboBox cboCaptureSrc;
        private System.Windows.Forms.NumericUpDown numDiBit;
        private System.Windows.Forms.Label lblDiBit;

        private System.Windows.Forms.PictureBox picConveyor;

        private System.Windows.Forms.Panel grpGlobal;
        private System.Windows.Forms.Button btnAllEnable;
        private System.Windows.Forms.Button btnAllDisable;
        private System.Windows.Forms.Button btnAllFaultReset;

        private System.Windows.Forms.Panel pnlAlarmBanner;
        private System.Windows.Forms.Label lblAlarmBanner;
        private System.Windows.Forms.Label lblAlarmCount;
        private System.Windows.Forms.Button btnAlarmAck;
        private System.Windows.Forms.DataGridView gridAlarms;

        private System.Windows.Forms.RichTextBox txtLog;
    }
}
