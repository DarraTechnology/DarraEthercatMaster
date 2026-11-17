namespace STF_EC_CSP_PP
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
        /// 本文件只保留控件字段声明，字段名与业务逻辑保持一致。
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
        private System.Windows.Forms.Label lblAxisCount;

        // 轴总览
        private CardPanel grpOverview;
        private System.Windows.Forms.DataGridView gridAxes;

        // 全局控制
        private CardPanel grpGlobal;
        private System.Windows.Forms.Button btnAllEnable;
        private System.Windows.Forms.Button btnAllDisable;
        private System.Windows.Forms.Button btnAllFaultReset;
        private System.Windows.Forms.Button btnAllHome;
        private System.Windows.Forms.Button btnAllEStop;

        // 选定轴控制
        private CardPanel grpAxis;
        private System.Windows.Forms.Label lblSelAxis;
        private System.Windows.Forms.Button btnEnable;
        private System.Windows.Forms.Button btnDisable;
        private System.Windows.Forms.Button btnFaultReset;
        private System.Windows.Forms.Button btnJogReverse;
        private System.Windows.Forms.Button btnJogForward;
        private System.Windows.Forms.NumericUpDown numTargetDeg;
        private System.Windows.Forms.Button btnAbsMove;
        private System.Windows.Forms.Button btnRelMove;
        private System.Windows.Forms.Button btnHome;
        private System.Windows.Forms.Label lblParam;
        private System.Windows.Forms.NumericUpDown numParam;
        private System.Windows.Forms.Label lblParamHint;

        // 日志
        private CardPanel grpLog;
        private System.Windows.Forms.RichTextBox txtLog;
    }
}
