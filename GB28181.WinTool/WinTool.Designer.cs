namespace GB28181.WinTool
{
    partial class WinTool
    {
        /// <summary>
        /// 必需的设计器变量。
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// 清理所有正在使用的资源。
        /// </summary>
        /// <param name="disposing">如果应释放托管资源，为 true；否则为 false。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows 窗体设计器生成的代码

        /// <summary>
        /// 设计器支持所需的方法 - 不要
        /// 使用代码编辑器修改此方法的内容。
        /// </summary>
        private void InitializeComponent()
        {
            this.gbxServer = new System.Windows.Forms.GroupBox();
            this.lblKeepalive = new System.Windows.Forms.Label();
            this.txtKeepalive = new System.Windows.Forms.TextBox();
            this.lblPlatformPort = new System.Windows.Forms.Label();
            this.txtPlatformPort = new System.Windows.Forms.TextBox();
            this.lblPlatformIp = new System.Windows.Forms.Label();
            this.txtPlatformIp = new System.Windows.Forms.TextBox();
            this.gbxIdentity = new System.Windows.Forms.GroupBox();
            this.lblRegState = new System.Windows.Forms.Label();
            this.btnDisconnect = new System.Windows.Forms.Button();
            this.btnConnect = new System.Windows.Forms.Button();
            this.lblChannelId = new System.Windows.Forms.Label();
            this.txtChannelId = new System.Windows.Forms.TextBox();
            this.lblDeviceId = new System.Windows.Forms.Label();
            this.txtDeviceId = new System.Windows.Forms.TextBox();
            this.lblPlatformId = new System.Windows.Forms.Label();
            this.txtPlatformId = new System.Windows.Forms.TextBox();
            this.gbxMedia = new System.Windows.Forms.GroupBox();
            this.lblMediaIp = new System.Windows.Forms.Label();
            this.txtMediaIp = new System.Windows.Forms.TextBox();
            this.lblMediaPort = new System.Windows.Forms.Label();
            this.txtMediaPort = new System.Windows.Forms.TextBox();
            this.lblSsrc = new System.Windows.Forms.Label();
            this.txtSsrc = new System.Windows.Forms.TextBox();
            this.lblLocalPort = new System.Windows.Forms.Label();
            this.txtLocalPort = new System.Windows.Forms.TextBox();
            this.gbxCapture = new System.Windows.Forms.GroupBox();
            this.lblCaptureState = new System.Windows.Forms.Label();
            this.btnCaptureStop = new System.Windows.Forms.Button();
            this.btnCaptureStart = new System.Windows.Forms.Button();
            this.numBitrate = new System.Windows.Forms.NumericUpDown();
            this.lblBitrate = new System.Windows.Forms.Label();
            this.numFps = new System.Windows.Forms.NumericUpDown();
            this.lblFps = new System.Windows.Forms.Label();
            this.comboResolution = new System.Windows.Forms.ComboBox();
            this.lblResolution = new System.Windows.Forms.Label();
            this.comboCameras = new System.Windows.Forms.ComboBox();
            this.lblCamera = new System.Windows.Forms.Label();
            this.lblMic = new System.Windows.Forms.Label();
            this.comboMics = new System.Windows.Forms.ComboBox();
            this.rbCamera = new System.Windows.Forms.RadioButton();
            this.rbScreen = new System.Windows.Forms.RadioButton();
            this.gbxPush = new System.Windows.Forms.GroupBox();
            this.lblStats = new System.Windows.Forms.Label();
            this.lblInvite = new System.Windows.Forms.Label();
            this.gbxLog = new System.Windows.Forms.GroupBox();
            this.txtLog = new System.Windows.Forms.TextBox();
            this.gbxServer.SuspendLayout();
            this.gbxMedia.SuspendLayout();
            this.gbxIdentity.SuspendLayout();
            this.gbxCapture.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)(this.numBitrate)).BeginInit();
            ((System.ComponentModel.ISupportInitialize)(this.numFps)).BeginInit();
            this.gbxPush.SuspendLayout();
            this.gbxLog.SuspendLayout();
            this.SuspendLayout();
            // 
            // gbxServer（服务端配置）
            // 
            this.gbxServer.Controls.Add(this.lblKeepalive);
            this.gbxServer.Controls.Add(this.txtKeepalive);
            this.gbxServer.Controls.Add(this.lblPlatformPort);
            this.gbxServer.Controls.Add(this.txtPlatformPort);
            this.gbxServer.Controls.Add(this.lblPlatformIp);
            this.gbxServer.Controls.Add(this.txtPlatformIp);
            this.gbxServer.Location = new System.Drawing.Point(12, 12);
            this.gbxServer.Name = "gbxServer";
            this.gbxServer.Size = new System.Drawing.Size(876, 80);
            this.gbxServer.TabIndex = 0;
            this.gbxServer.TabStop = false;
            this.gbxServer.Text = "服务端配置";
            // 
            // lblPlatformIp
            // 
            this.lblPlatformIp.AutoSize = true;
            this.lblPlatformIp.Location = new System.Drawing.Point(12, 32);
            this.lblPlatformIp.Name = "lblPlatformIp";
            this.lblPlatformIp.Size = new System.Drawing.Size(68, 17);
            this.lblPlatformIp.TabIndex = 5;
            this.lblPlatformIp.Text = "平台地址";
            // 
            // txtPlatformIp
            // 
            this.txtPlatformIp.Location = new System.Drawing.Point(84, 28);
            this.txtPlatformIp.Name = "txtPlatformIp";
            this.txtPlatformIp.Size = new System.Drawing.Size(110, 23);
            this.txtPlatformIp.TabIndex = 4;
            this.txtPlatformIp.PlaceholderText = "如 192.168.197.31";
            // 
            // lblPlatformPort
            // 
            this.lblPlatformPort.AutoSize = true;
            this.lblPlatformPort.Location = new System.Drawing.Point(210, 32);
            this.lblPlatformPort.Name = "lblPlatformPort";
            this.lblPlatformPort.Size = new System.Drawing.Size(32, 17);
            this.lblPlatformPort.TabIndex = 7;
            this.lblPlatformPort.Text = "端口";
            // 
            // txtPlatformPort
            // 
            this.txtPlatformPort.Location = new System.Drawing.Point(246, 28);
            this.txtPlatformPort.Name = "txtPlatformPort";
            this.txtPlatformPort.Size = new System.Drawing.Size(60, 23);
            this.txtPlatformPort.TabIndex = 6;
            this.txtPlatformPort.Text = "5061";
            // 
            // lblPlatformId
            // 
            this.lblPlatformId.AutoSize = true;
            this.lblPlatformId.Location = new System.Drawing.Point(12, 32);
            this.lblPlatformId.Name = "lblPlatformId";
            this.lblPlatformId.Size = new System.Drawing.Size(68, 17);
            this.lblPlatformId.TabIndex = 9;
            this.lblPlatformId.Text = "平台编码";
            // 
            // txtPlatformId
            // 
            this.txtPlatformId.Location = new System.Drawing.Point(84, 28);
            this.txtPlatformId.Name = "txtPlatformId";
            this.txtPlatformId.Size = new System.Drawing.Size(170, 23);
            this.txtPlatformId.TabIndex = 8;
            this.txtPlatformId.Text = "34020000002000000001";
            // 
            // gbxMedia（媒体配置）
            // 
            this.gbxMedia.Controls.Add(this.lblMediaIp);
            this.gbxMedia.Controls.Add(this.txtMediaIp);
            this.gbxMedia.Controls.Add(this.lblMediaPort);
            this.gbxMedia.Controls.Add(this.txtMediaPort);
            this.gbxMedia.Controls.Add(this.lblSsrc);
            this.gbxMedia.Controls.Add(this.txtSsrc);
            this.gbxMedia.Controls.Add(this.lblLocalPort);
            this.gbxMedia.Controls.Add(this.txtLocalPort);
            this.gbxMedia.Location = new System.Drawing.Point(12, 238);
            this.gbxMedia.Name = "gbxMedia";
            this.gbxMedia.Size = new System.Drawing.Size(876, 80);
            this.gbxMedia.TabIndex = 1;
            this.gbxMedia.TabStop = false;
            this.gbxMedia.Text = "媒体配置";
            // 
            // lblMediaIp
            // 
            this.lblMediaIp.AutoSize = true;
            this.lblMediaIp.Location = new System.Drawing.Point(12, 32);
            this.lblMediaIp.Name = "lblMediaIp";
            this.lblMediaIp.Size = new System.Drawing.Size(68, 17);
            this.lblMediaIp.TabIndex = 1;
            this.lblMediaIp.Text = "本机媒体IP";
            // 
            // txtMediaIp
            // 
            this.txtMediaIp.Location = new System.Drawing.Point(84, 28);
            this.txtMediaIp.Name = "txtMediaIp";
            this.txtMediaIp.Size = new System.Drawing.Size(110, 23);
            this.txtMediaIp.TabIndex = 0;
            // 
            // lblMediaPort
            // 
            this.lblMediaPort.AutoSize = true;
            this.lblMediaPort.Location = new System.Drawing.Point(210, 32);
            this.lblMediaPort.Name = "lblMediaPort";
            this.lblMediaPort.Size = new System.Drawing.Size(80, 17);
            this.lblMediaPort.TabIndex = 3;
            this.lblMediaPort.Text = "媒体发送端口";
            // 
            // txtMediaPort
            // 
            this.txtMediaPort.Location = new System.Drawing.Point(294, 28);
            this.txtMediaPort.Name = "txtMediaPort";
            this.txtMediaPort.Size = new System.Drawing.Size(60, 23);
            this.txtMediaPort.TabIndex = 2;
            this.txtMediaPort.Text = "20000";
            // 
            // lblSsrc
            // 
            this.lblSsrc.AutoSize = true;
            this.lblSsrc.Location = new System.Drawing.Point(380, 32);
            this.lblSsrc.Name = "lblSsrc";
            this.lblSsrc.Size = new System.Drawing.Size(116, 17);
            this.lblSsrc.TabIndex = 13;
            this.lblSsrc.Text = "SSRC(留空自动)";
            // 
            // txtSsrc
            // 
            this.txtSsrc.Location = new System.Drawing.Point(500, 28);
            this.txtSsrc.Name = "txtSsrc";
            this.txtSsrc.Size = new System.Drawing.Size(100, 23);
            this.txtSsrc.TabIndex = 12;
            // 
            // lblLocalPort
            // 
            this.lblLocalPort.AutoSize = true;
            this.lblLocalPort.Location = new System.Drawing.Point(620, 32);
            this.lblLocalPort.Name = "lblLocalPort";
            this.lblLocalPort.Size = new System.Drawing.Size(80, 17);
            this.lblLocalPort.TabIndex = 11;
            this.lblLocalPort.Text = "本机SIP端口";
            // 
            // txtLocalPort
            // 
            this.txtLocalPort.Location = new System.Drawing.Point(704, 28);
            this.txtLocalPort.Name = "txtLocalPort";
            this.txtLocalPort.Size = new System.Drawing.Size(64, 23);
            this.txtLocalPort.TabIndex = 10;
            this.txtLocalPort.Text = "5060";
            // 
            // gbxIdentity（设备与平台编码）
            // 
            this.gbxIdentity.Controls.Add(this.lblPlatformId);
            this.gbxIdentity.Controls.Add(this.txtPlatformId);
            this.gbxIdentity.Controls.Add(this.lblRegState);
            this.gbxIdentity.Controls.Add(this.btnDisconnect);
            this.gbxIdentity.Controls.Add(this.btnConnect);
            this.gbxIdentity.Controls.Add(this.lblChannelId);
            this.gbxIdentity.Controls.Add(this.txtChannelId);
            this.gbxIdentity.Controls.Add(this.lblDeviceId);
            this.gbxIdentity.Controls.Add(this.txtDeviceId);
            this.gbxIdentity.Location = new System.Drawing.Point(12, 100);
            this.gbxIdentity.Name = "gbxIdentity";
            this.gbxIdentity.Size = new System.Drawing.Size(876, 130);
            this.gbxIdentity.TabIndex = 2;
            this.gbxIdentity.TabStop = false;
            this.gbxIdentity.Text = "设备与平台编码";
            // 
            // lblRegState
            // 
            this.lblRegState.AutoSize = true;
            this.lblRegState.Location = new System.Drawing.Point(12, 68);
            this.lblRegState.Name = "lblRegState";
            this.lblRegState.Size = new System.Drawing.Size(120, 17);
            this.lblRegState.TabIndex = 18;
            this.lblRegState.Text = "注册状态：未注册";
            this.lblRegState.ForeColor = System.Drawing.Color.Red;
            // 
            // btnDisconnect
            // 
            this.btnDisconnect.Location = new System.Drawing.Point(790, 66);
            this.btnDisconnect.Name = "btnDisconnect";
            this.btnDisconnect.Size = new System.Drawing.Size(68, 30);
            this.btnDisconnect.TabIndex = 17;
            this.btnDisconnect.Text = "断开";
            this.btnDisconnect.UseVisualStyleBackColor = true;
            this.btnDisconnect.Click += new System.EventHandler(this.btnDisconnect_Click);
            // 
            // btnConnect
            // 
            this.btnConnect.Location = new System.Drawing.Point(710, 66);
            this.btnConnect.Name = "btnConnect";
            this.btnConnect.Size = new System.Drawing.Size(74, 30);
            this.btnConnect.TabIndex = 16;
            this.btnConnect.Text = "连接平台";
            this.btnConnect.UseVisualStyleBackColor = true;
            this.btnConnect.Click += new System.EventHandler(this.btnConnect_Click);
            // 
            // lblKeepalive（服务端配置卡片内）
            // 
            this.lblKeepalive.AutoSize = true;
            this.lblKeepalive.Location = new System.Drawing.Point(330, 32);
            this.lblKeepalive.Name = "lblKeepalive";
            this.lblKeepalive.Size = new System.Drawing.Size(68, 17);
            this.lblKeepalive.TabIndex = 15;
            this.lblKeepalive.Text = "心跳(秒)";
            // 
            // txtKeepalive（服务端配置卡片内）
            // 
            this.txtKeepalive.Location = new System.Drawing.Point(402, 28);
            this.txtKeepalive.Name = "txtKeepalive";
            this.txtKeepalive.Size = new System.Drawing.Size(50, 23);
            this.txtKeepalive.TabIndex = 14;
            this.txtKeepalive.Text = "5";
            // 
            // lblChannelId
            // 
            this.lblChannelId.AutoSize = true;
            this.lblChannelId.Location = new System.Drawing.Point(540, 32);
            this.lblChannelId.Name = "lblChannelId";
            this.lblChannelId.Size = new System.Drawing.Size(68, 17);
            this.lblChannelId.TabIndex = 20;
            this.lblChannelId.Text = "通道编码";
            // 
            // txtChannelId
            // 
            this.txtChannelId.Location = new System.Drawing.Point(612, 28);
            this.txtChannelId.Name = "txtChannelId";
            this.txtChannelId.Size = new System.Drawing.Size(100, 23);
            this.txtChannelId.TabIndex = 21;
            // 
            // lblDeviceId
            // 
            this.lblDeviceId.AutoSize = true;
            this.lblDeviceId.Location = new System.Drawing.Point(280, 32);
            this.lblDeviceId.Name = "lblDeviceId";
            this.lblDeviceId.Size = new System.Drawing.Size(68, 17);
            this.lblDeviceId.TabIndex = 9;
            this.lblDeviceId.Text = "设备编码";
            // 
            // txtDeviceId
            // 
            this.txtDeviceId.Location = new System.Drawing.Point(352, 28);
            this.txtDeviceId.Name = "txtDeviceId";
            this.txtDeviceId.Size = new System.Drawing.Size(160, 23);
            this.txtDeviceId.TabIndex = 8;
            this.txtDeviceId.Text = "34020000001010000001";
            // 
            // gbxCapture（采集与编码）
            // 
            this.gbxCapture.Controls.Add(this.lblMic);
            this.gbxCapture.Controls.Add(this.comboMics);
            this.gbxCapture.Controls.Add(this.lblCaptureState);
            this.gbxCapture.Controls.Add(this.btnCaptureStop);
            this.gbxCapture.Controls.Add(this.btnCaptureStart);
            this.gbxCapture.Controls.Add(this.numBitrate);
            this.gbxCapture.Controls.Add(this.lblBitrate);
            this.gbxCapture.Controls.Add(this.numFps);
            this.gbxCapture.Controls.Add(this.lblFps);
            this.gbxCapture.Controls.Add(this.comboResolution);
            this.gbxCapture.Controls.Add(this.lblResolution);
            this.gbxCapture.Controls.Add(this.comboCameras);
            this.gbxCapture.Controls.Add(this.lblCamera);
            this.gbxCapture.Controls.Add(this.rbCamera);
            this.gbxCapture.Controls.Add(this.rbScreen);
            this.gbxCapture.Location = new System.Drawing.Point(12, 326);
            this.gbxCapture.Name = "gbxCapture";
            this.gbxCapture.Size = new System.Drawing.Size(876, 150);
            this.gbxCapture.TabIndex = 3;
            this.gbxCapture.TabStop = false;
            this.gbxCapture.Text = "采集与编码";
            // 
            // lblCaptureState
            // 
            this.lblCaptureState.AutoSize = true;
            this.lblCaptureState.Location = new System.Drawing.Point(270, 112);
            this.lblCaptureState.Name = "lblCaptureState";
            this.lblCaptureState.Size = new System.Drawing.Size(140, 17);
            this.lblCaptureState.TabIndex = 14;
            this.lblCaptureState.Text = "采集状态：未启动";
            this.lblCaptureState.ForeColor = System.Drawing.Color.Red;
            // 
            // btnCaptureStop
            // 
            this.btnCaptureStop.Location = new System.Drawing.Point(800, 60);
            this.btnCaptureStop.Name = "btnCaptureStop";
            this.btnCaptureStop.Size = new System.Drawing.Size(68, 30);
            this.btnCaptureStop.TabIndex = 13;
            this.btnCaptureStop.Text = "停止采集";
            this.btnCaptureStop.UseVisualStyleBackColor = true;
            this.btnCaptureStop.Click += new System.EventHandler(this.btnCaptureStop_Click);
            // 
            // btnCaptureStart
            // 
            this.btnCaptureStart.Location = new System.Drawing.Point(720, 60);
            this.btnCaptureStart.Name = "btnCaptureStart";
            this.btnCaptureStart.Size = new System.Drawing.Size(74, 30);
            this.btnCaptureStart.TabIndex = 12;
            this.btnCaptureStart.Text = "启动采集";
            this.btnCaptureStart.UseVisualStyleBackColor = true;
            this.btnCaptureStart.Click += new System.EventHandler(this.btnCaptureStart_Click);
            // 
            // numBitrate
            // 
            this.numBitrate.Increment = new decimal(new int[] { 100, 0, 0, 0 });
            this.numBitrate.Location = new System.Drawing.Point(72, 64);
            this.numBitrate.Maximum = new decimal(new int[] { 8000, 0, 0, 0 });
            this.numBitrate.Minimum = new decimal(new int[] { 100, 0, 0, 0 });
            this.numBitrate.Name = "numBitrate";
            this.numBitrate.Size = new System.Drawing.Size(80, 23);
            this.numBitrate.TabIndex = 9;
            this.numBitrate.Value = new decimal(new int[] { 1024, 0, 0, 0 });
            // 
            // lblBitrate
            // 
            this.lblBitrate.AutoSize = true;
            this.lblBitrate.Location = new System.Drawing.Point(12, 68);
            this.lblBitrate.Name = "lblBitrate";
            this.lblBitrate.Size = new System.Drawing.Size(56, 17);
            this.lblBitrate.TabIndex = 8;
            this.lblBitrate.Text = "码率kbps";
            // 
            // numFps
            // 
            this.numFps.Location = new System.Drawing.Point(660, 28);
            this.numFps.Maximum = new decimal(new int[] { 60, 0, 0, 0 });
            this.numFps.Minimum = new decimal(new int[] { 1, 0, 0, 0 });
            this.numFps.Name = "numFps";
            this.numFps.Size = new System.Drawing.Size(56, 23);
            this.numFps.TabIndex = 7;
            this.numFps.Value = new decimal(new int[] { 15, 0, 0, 0 });
            // 
            // lblFps
            // 
            this.lblFps.AutoSize = true;
            this.lblFps.Location = new System.Drawing.Point(630, 32);
            this.lblFps.Name = "lblFps";
            this.lblFps.Size = new System.Drawing.Size(28, 17);
            this.lblFps.TabIndex = 6;
            this.lblFps.Text = "帧率";
            // 
            // comboResolution
            // 
            this.comboResolution.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
            this.comboResolution.Items.AddRange(new object[] { "320x240", "640x480", "960x540", "1280x720", "原始分辨率（不缩放）" });
            this.comboResolution.Location = new System.Drawing.Point(498, 28);
            this.comboResolution.Name = "comboResolution";
            this.comboResolution.Size = new System.Drawing.Size(120, 25);
            this.comboResolution.TabIndex = 5;
            // 
            // lblResolution
            // 
            this.lblResolution.AutoSize = true;
            this.lblResolution.Location = new System.Drawing.Point(430, 32);
            this.lblResolution.Name = "lblResolution";
            this.lblResolution.Size = new System.Drawing.Size(56, 17);
            this.lblResolution.TabIndex = 4;
            this.lblResolution.Text = "分辨率";
            // 
            // comboCameras
            // 
            this.comboCameras.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
            this.comboCameras.Enabled = false;
            this.comboCameras.Location = new System.Drawing.Point(238, 28);
            this.comboCameras.Name = "comboCameras";
            this.comboCameras.Size = new System.Drawing.Size(180, 25);
            this.comboCameras.TabIndex = 3;
            // 
            // lblCamera
            // 
            this.lblCamera.AutoSize = true;
            this.lblCamera.Location = new System.Drawing.Point(170, 32);
            this.lblCamera.Name = "lblCamera";
            this.lblCamera.Size = new System.Drawing.Size(56, 17);
            this.lblCamera.TabIndex = 2;
            this.lblCamera.Text = "摄像头";
            // 
            // lblMic
            // 
            this.lblMic.AutoSize = true;
            this.lblMic.Location = new System.Drawing.Point(12, 112);
            this.lblMic.Name = "lblMic";
            this.lblMic.Size = new System.Drawing.Size(56, 17);
            this.lblMic.TabIndex = 16;
            this.lblMic.Text = "麦克风";
            // 
            // comboMics
            // 
            this.comboMics.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
            this.comboMics.Items.AddRange(new object[] { "（不采集音频）" });
            this.comboMics.Location = new System.Drawing.Point(72, 108);
            this.comboMics.Name = "comboMics";
            this.comboMics.Size = new System.Drawing.Size(180, 25);
            this.comboMics.TabIndex = 15;
            // 
            // rbCamera
            // 
            this.rbCamera.AutoSize = true;
            this.rbCamera.Location = new System.Drawing.Point(90, 30);
            this.rbCamera.Name = "rbCamera";
            this.rbCamera.Size = new System.Drawing.Size(74, 21);
            this.rbCamera.TabIndex = 1;
            this.rbCamera.Text = "摄像头";
            this.rbCamera.UseVisualStyleBackColor = true;
            this.rbCamera.CheckedChanged += new System.EventHandler(this.rbCamera_CheckedChanged);
            // 
            // rbScreen
            // 
            this.rbScreen.AutoSize = true;
            this.rbScreen.Checked = true;
            this.rbScreen.Location = new System.Drawing.Point(12, 30);
            this.rbScreen.Name = "rbScreen";
            this.rbScreen.Size = new System.Drawing.Size(62, 21);
            this.rbScreen.TabIndex = 0;
            this.rbScreen.TabStop = true;
            this.rbScreen.Text = "屏幕";
            this.rbScreen.UseVisualStyleBackColor = true;
            // 
            // gbxPush（推流状态）
            // 
            this.gbxPush.Controls.Add(this.lblStats);
            this.gbxPush.Controls.Add(this.lblInvite);
            this.gbxPush.Location = new System.Drawing.Point(12, 484);
            this.gbxPush.Name = "gbxPush";
            this.gbxPush.Size = new System.Drawing.Size(876, 96);
            this.gbxPush.TabIndex = 4;
            this.gbxPush.TabStop = false;
            this.gbxPush.Text = "推流状态";
            // 
            // lblStats
            // 
            this.lblStats.AutoSize = true;
            this.lblStats.Location = new System.Drawing.Point(12, 62);
            this.lblStats.Name = "lblStats";
            this.lblStats.Size = new System.Drawing.Size(160, 17);
            this.lblStats.TabIndex = 1;
            this.lblStats.Text = "已发：0 包 / 0 KB / 0 kbps";
            // 
            // lblInvite
            // 
            this.lblInvite.AutoSize = true;
            this.lblInvite.Location = new System.Drawing.Point(12, 32);
            this.lblInvite.Name = "lblInvite";
            this.lblInvite.Size = new System.Drawing.Size(200, 17);
            this.lblInvite.TabIndex = 0;
            this.lblInvite.Text = "点播：等待平台点播";
            this.lblInvite.ForeColor = System.Drawing.Color.Gray;
            // 
            // gbxLog（日志）
            // 
            this.gbxLog.Controls.Add(this.txtLog);
            this.gbxLog.Location = new System.Drawing.Point(12, 588);
            this.gbxLog.Name = "gbxLog";
            this.gbxLog.Size = new System.Drawing.Size(876, 184);
            this.gbxLog.TabIndex = 5;
            this.gbxLog.TabStop = false;
            this.gbxLog.Text = "日志";
            // 
            // txtLog
            // 
            this.txtLog.BackColor = System.Drawing.Color.FromArgb(24, 24, 24);
            this.txtLog.Font = new System.Drawing.Font("Consolas", 9F);
            this.txtLog.ForeColor = System.Drawing.Color.LightGray;
            this.txtLog.Location = new System.Drawing.Point(16, 30);
            this.txtLog.Multiline = true;
            this.txtLog.Name = "txtLog";
            this.txtLog.ReadOnly = true;
            this.txtLog.ScrollBars = System.Windows.Forms.ScrollBars.Vertical;
            this.txtLog.Size = new System.Drawing.Size(844, 138);
            this.txtLog.TabIndex = 0;
            this.txtLog.WordWrap = false;
            // 
            // WinTool
            // 
            this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 17F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.ClientSize = new System.Drawing.Size(900, 786);
            this.Controls.Add(this.gbxLog);
            this.Controls.Add(this.gbxPush);
            this.Controls.Add(this.gbxCapture);
            this.Controls.Add(this.gbxIdentity);
            this.Controls.Add(this.gbxMedia);
            this.Controls.Add(this.gbxServer);
            this.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.Name = "WinTool";
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Text = "GB28181 采集推流客户端";
            this.FormClosing += new System.Windows.Forms.FormClosingEventHandler(this.WinTool_FormClosing);
            this.Load += new System.EventHandler(this.WinTool_Load);
            this.gbxServer.ResumeLayout(false);
            this.gbxServer.PerformLayout();
            this.gbxMedia.ResumeLayout(false);
            this.gbxMedia.PerformLayout();
            this.gbxIdentity.ResumeLayout(false);
            this.gbxIdentity.PerformLayout();
            this.gbxCapture.ResumeLayout(false);
            this.gbxCapture.PerformLayout();
            ((System.ComponentModel.ISupportInitialize)(this.numBitrate)).EndInit();
            ((System.ComponentModel.ISupportInitialize)(this.numFps)).EndInit();
            this.gbxPush.ResumeLayout(false);
            this.gbxPush.PerformLayout();
            this.gbxLog.ResumeLayout(false);
            this.gbxLog.PerformLayout();
            this.ResumeLayout(false);
        }

        #endregion

        private System.Windows.Forms.GroupBox gbxServer;
        private System.Windows.Forms.Label lblPlatformIp;
        private System.Windows.Forms.TextBox txtPlatformIp;
        private System.Windows.Forms.Label lblPlatformPort;
        private System.Windows.Forms.TextBox txtPlatformPort;
        private System.Windows.Forms.Label lblPlatformId;
        private System.Windows.Forms.TextBox txtPlatformId;
        private System.Windows.Forms.GroupBox gbxMedia;
        private System.Windows.Forms.Label lblMediaIp;
        private System.Windows.Forms.TextBox txtMediaIp;
        private System.Windows.Forms.Label lblMediaPort;
        private System.Windows.Forms.TextBox txtMediaPort;
        private System.Windows.Forms.Label lblSsrc;
        private System.Windows.Forms.TextBox txtSsrc;
        private System.Windows.Forms.Label lblLocalPort;
        private System.Windows.Forms.TextBox txtLocalPort;
        private System.Windows.Forms.GroupBox gbxIdentity;
        private System.Windows.Forms.Label lblDeviceId;
        private System.Windows.Forms.TextBox txtDeviceId;
        private System.Windows.Forms.Label lblChannelId;
        private System.Windows.Forms.TextBox txtChannelId;
        private System.Windows.Forms.Label lblKeepalive;
        private System.Windows.Forms.TextBox txtKeepalive;
        private System.Windows.Forms.Button btnConnect;
        private System.Windows.Forms.Button btnDisconnect;
        private System.Windows.Forms.Label lblRegState;
        private System.Windows.Forms.GroupBox gbxCapture;
        private System.Windows.Forms.RadioButton rbScreen;
        private System.Windows.Forms.RadioButton rbCamera;
        private System.Windows.Forms.Label lblCamera;
        private System.Windows.Forms.ComboBox comboCameras;
        private System.Windows.Forms.Label lblMic;
        private System.Windows.Forms.ComboBox comboMics;
        private System.Windows.Forms.Label lblResolution;
        private System.Windows.Forms.ComboBox comboResolution;
        private System.Windows.Forms.Label lblFps;
        private System.Windows.Forms.NumericUpDown numFps;
        private System.Windows.Forms.Label lblBitrate;
        private System.Windows.Forms.NumericUpDown numBitrate;
        private System.Windows.Forms.Button btnCaptureStart;
        private System.Windows.Forms.Button btnCaptureStop;
        private System.Windows.Forms.Label lblCaptureState;
        private System.Windows.Forms.GroupBox gbxPush;
        private System.Windows.Forms.Label lblInvite;
        private System.Windows.Forms.Label lblStats;
        private System.Windows.Forms.GroupBox gbxLog;
        private System.Windows.Forms.TextBox txtLog;
    }
}
