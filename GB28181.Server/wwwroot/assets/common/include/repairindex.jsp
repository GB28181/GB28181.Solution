<%@ page contentType="text/html; charset=UTF-8"%>
<%@ include file="/common/include/jsp"%>
<!DOCTYPE html PUBLIC "-//W3C//DTD XHTML 1.0 Transitional//EN" "http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd">
<html xmlns="http://www.w3.org/1999/xhtml">
<head>
<meta http-equiv="X-UA-Compatible" content="IE=emulateIE7" />
<meta http-equiv="Content-Type" content="text/html; charset=utf-8" />
<link rel="stylesheet" href="${root}/common/css/sapar.css" />
<link rel="stylesheet" href="${root}/common/css/index_inner.css" />

<title>工单系统</title>
</head>

<body>
<div id="container">
    <div id="bd">
    	<div class="wrap clearfix">
        	<div class="sidebar">
            	<h2 class="sidebar-header"><p>功能导航</p></h2>
                <ul class="nav">
                	<li class="office current"><div class="nav-header">
                		<a href="javascript:;" data-src="system_index.html" class="clearfix">
                			<span>系统首页</span><i class="icon"></i>
                		</a>
                	</div>
                	<ul class="subnav">
                            <li><a href="javascript:;" data-src="${root}/MyJsp.jsp">待付款订单</a></li>
                            <li><a href="javascript:;" data-src="my_order.html">处理中订单</a></li>
                            <li><a href="javascript:;" data-src="my_order.html">已出票订单</a></li>
                            <li><a href="javascript:;" data-src="my_order.html">已取消订单</a></li>
                            <li><a href="javascript:;" data-src="my_order.html">问题订单</a></li>
                        </ul>
                	</li>
                    <li class="gongwen"><div class="nav-header"><a href="javascript:;" data-src="my_info.html" class="clearfix"><span>我的资料信息</span><i class="icon"></i></a></div></li>
                    <li class="nav-info">
                    	<div class="nav-header"><a href="javascript:;" class="clearfix"><span>投诉与建议</span><i class="icon"></i></a></div>
                    </li>
                    <li class="konwledge">
                        <div class="nav-header">
                            <a href="javascript:;" data-src="login_times.html" class="clearfix"><span>登录记录查看</span><i class="icon"></i>
                            </a>
                        </div>
                    </li>
                    <li class="agency"><div class="nav-header"><a href="javascript:;" data-src="airline_info.html" class="clearfix"><span>航空公司信息</span><i class="icon"></i></a></div></li>
                    <li class="email"><div class="nav-header"><a href="javascript:;" data-src="airport_info.html" class="clearfix"><span>机场信息</span><i class="icon"></i></a></div></li>
                    <li class="email"><div class="nav-header"><a href="javascript:;" data-src="ol_checkin.html" class="clearfix"><span>网上值机</span><i class="icon"></i></a></div></li>
                    <li class="system"><div class="nav-header"><a href="javascript:;" data-src="pwd_modify.html" class="clearfix"><span>密码修改</span><i class="icon"></i></a></div></li>
                </ul>
            </div>
            <div class="content">
            	<iframe src="${root}/MyJsp.jsp" id="iframe" width="100%" height="100%" frameborder="0"></iframe>
            </div>
        </div>
    </div>
</div>
</body>
<script type="text/javascript" src="${root}/common/js/jquery.js"></script>
<script type="text/javascript" src="${root}/common/js/sapar.js"></script>
<script type="text/javascript" src="${root}/common/js/index_inner.js"></script>

</html>

