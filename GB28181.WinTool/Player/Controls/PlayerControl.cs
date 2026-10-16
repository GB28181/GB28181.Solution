using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using GB28181.WinTool.Codec;
using GB28181.WinTool.Media;
using StreamingKit;

namespace GB28181.WinTool
{
    public partial class PlayerControl : UserControl
    {
        private MediaPlayer _player = null;
        public PlayerControl()
        {
            InitializeComponent(); 
        }

        public void Play(MediaFrame frame)
        {
            _player.Play(frame);

        }
        public void Start()
        {
            // 防止重复 Start 泄漏上一个播放器（其线程/解码器不会被回收）
            if (_player != null)
            {
                _player.Stop();
            }
            YUVGDIDraw draw = new YUVGDIDraw(this);
            _player = new MediaPlayer(draw, false);
            _player.Start();
        }
        public void Stop()
        {
            // Start() 之前 _player 为 null：直接调用会 NRE（例如未启动就点「停止」）
            if (_player != null)
            {
                _player.Stop();
            }
        }
    }
}
