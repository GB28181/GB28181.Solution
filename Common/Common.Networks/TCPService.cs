using Common.Generic;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Common.Networks
{
	public class TCPService
	{
		private int _maxConnect = 256;

		private int _port = -1;

		private Socket _sock = null;

		private volatile bool _working = false;

		private Thread _thread = null;

		public int Port => _port;

		public event EventHandler<EventArgsEx<Socket>> Accepted;

		public TCPService(int port, int macConnect = 256)
		{
			_port = port;
			_maxConnect = macConnect;
		}

		public void Start()
		{
			lock (this)
			{
				if (!_working)
				{
					_working = true;
					_thread = new Thread(AcceptThread);
					_thread.Start();
				}
			}
		}

		public void Stop()
		{
			lock (this)
			{
				if (_working)
				{
					_working = false;

					// 先关闭监听套接字，让阻塞在 Accept() 的线程自己退出；
					// 不能再用 Thread.Abort()：.NET Core 3.0+ 会抛 PlatformNotSupportedException，
					// 而这里没有 try/catch，等于 Stop() 直接抛异常且线程根本停不下来。
					try
					{
						if (_sock != null)
						{
							_sock.Close();
							_sock.Dispose();
							_sock = null;
						}
					}
					catch (Exception)
					{
					}

					var thread = _thread;
					_thread = null;
					if (thread != null)
					{
						try
						{
							thread.Join(1000);
						}
						catch (Exception)
						{
						}
					}
				}
			}
		}

		private void AcceptThread()
		{
			_sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
			_sock.Bind(new IPEndPoint(IPAddress.Any, _port));
			_sock.Listen(_maxConnect);
			while (_working)
			{
				Socket state;
				try
				{
					state = _sock.Accept();
				}
				catch (Exception)
				{
					// 监听套接字被关闭（Stop）时 Accept 会抛异常，这是正常退出路径
					break;
				}
				ThreadPool.QueueUserWorkItem(OnAccept, state);
			}
		}

		private void OnAccept(object obj)
		{
			Socket socket = (Socket)obj;
			try
			{
				if (this.Accepted != null)
				{
					this.Accepted(this, new EventArgsEx<Socket>(socket));
				}
			}
			catch (Exception value)
			{
				try
				{
					if (socket != null)
					{
						socket.Close();
						socket.Dispose();
					}
				}
				catch
				{
				}
				Console.WriteLine(value);
			}
		}
	}
}
