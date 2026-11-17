namespace Darra_EtherCAT_Test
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

        /// <summary>
        /// 界面由 Ui/MainForm.Layout.cs 的 BuildUi() 统一搭建：1280×840 卡片式布局。
        /// 本文件只保留控件字段声明，字段名与事件接线与业务逻辑保持一致。
        /// </summary>
        private void InitializeComponent()
        {
            BuildUi();
        }

        // 连接区域
        private System.Windows.Forms.ComboBox cboMode;
        private System.Windows.Forms.Button btnConnect;
        private System.Windows.Forms.Button btnDisconnect;
        private System.Windows.Forms.Label lblStatus;

        // 状态监控
        private CardPanel grpStatus;
        private System.Windows.Forms.Label lblDriveState;
        private System.Windows.Forms.Label lblStatusWord;
        private System.Windows.Forms.Label lblErrorCode;
        private System.Windows.Forms.Label lblActualPosition;
        private System.Windows.Forms.Label lblTargetPositionDisplay;
        private System.Windows.Forms.Label lblActualVelocity;

        // CSP 控制
        private CardPanel grpCSP;
        private System.Windows.Forms.Button btnCSP_Enable;
        private System.Windows.Forms.Button btnCSP_Disable;
        private System.Windows.Forms.Button btnCSP_FaultReset;
        private System.Windows.Forms.NumericUpDown numCSP_StepPerCycle;
        private System.Windows.Forms.Label lblCSP_SpeedCalc;
        private System.Windows.Forms.NumericUpDown numCSP_AbsPosition;
        private System.Windows.Forms.Button btnCSP_AbsMove;
        private System.Windows.Forms.NumericUpDown numCSP_RelDistance;
        private System.Windows.Forms.Button btnCSP_RelMove;
        private System.Windows.Forms.Button btnCSP_JogReverse;
        private System.Windows.Forms.Button btnCSP_JogForward;
        private System.Windows.Forms.Button btnCSP_Home;

        // PP 控制
        private CardPanel grpPP;
        private System.Windows.Forms.Button btnPP_Enable;
        private System.Windows.Forms.Button btnPP_Disable;
        private System.Windows.Forms.Button btnPP_FaultReset;
        private System.Windows.Forms.NumericUpDown numPP_ProfileVelocity;
        private System.Windows.Forms.NumericUpDown numPP_AbsPosition;
        private System.Windows.Forms.Button btnPP_AbsMove;
        private System.Windows.Forms.NumericUpDown numPP_RelDistance;
        private System.Windows.Forms.Button btnPP_RelMove;
        private System.Windows.Forms.Button btnPP_JogReverse;
        private System.Windows.Forms.Button btnPP_JogForward;
        private System.Windows.Forms.Button btnPP_Home;

        // 日志
        private CardPanel grpLog;
        private System.Windows.Forms.RichTextBox txtLog;
    }
}
