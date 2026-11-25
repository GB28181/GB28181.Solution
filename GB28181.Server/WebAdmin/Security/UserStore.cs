using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using GB28181.Server.Data;
using Microsoft.Data.Sqlite;

namespace GB28181.Server.WebAdmin.Security
{
    /// <summary>控制台用户（密码只存 PBKDF2 哈希）</summary>
    public sealed class UserRecord
    {
        public long Id { get; set; }
        public string Username { get; set; }
        public string PasswordHash { get; set; }
        public string DisplayName { get; set; }
        public string RoleCode { get; set; }
        public string RoleName { get; set; }
        public bool Enabled { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
        public string LastLoginAt { get; set; }
    }

    /// <summary>控制台角色：权限是菜单路径的逗号串，"*" 表示全部</summary>
    public sealed class RoleRecord
    {
        public string Code { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Permissions { get; set; }
        public bool Builtin { get; set; }
        public bool Enabled { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>可分配的权限项（与控制台菜单一一对应）</summary>
    public sealed class PermissionItem
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public string Group { get; set; }
    }

    /// <summary>
    /// 控制台账号体系：角色（gb_role）+ 用户（gb_user）+ 登录会话（gb_user_session）。
    ///
    /// 设计要点：
    ///  - 库与设备数据同库（state/gb28181.db，挂载卷），重建容器不丢账号；
    ///  - 密码 PBKDF2-SHA256（10 万次、16 字节盐），格式「迭代次数.盐.哈希」；
    ///  - 登录成功后发一个不透明 token（Cookie: gb_console），会话存库，默认 12 小时有效；
    ///  - 首次启动自动建内置角色与超级管理员 admin/admin123（已存在则不覆盖）。
    /// </summary>
    public static class UserStore
    {
        public const string CookieName = "gb_console";
        public const int SessionHours = 12;

        /// <summary>超级管理员账号（首次启动自动创建）</summary>
        public const string DefaultAdminUser = "admin";
        public const string DefaultAdminPassword = "admin123";
        public const string AdminRoleCode = "admin";

        /// <summary>控制台可分配的权限项：与 main.html 的菜单路径保持一致</summary>
        public static readonly IReadOnlyList<PermissionItem> PermissionItems = new List<PermissionItem>
        {
            new PermissionItem { Group = "监控中心", Path = "/pages/device.html", Name = "设备管理" },
            new PermissionItem { Group = "监控中心", Path = "/pages/device-map.html", Name = "设备位置" },
            new PermissionItem { Group = "监控中心", Path = "/pages/live-wall.html", Name = "多屏直播" },
            new PermissionItem { Group = "监控中心", Path = "/pages/video-square.html", Name = "视频广场" },
            new PermissionItem { Group = "监控中心", Path = "/pages/cloud-record.html", Name = "云录像记录" },
            new PermissionItem { Group = "监控中心", Path = "/pages/play-record.html", Name = "播放记录" },
            new PermissionItem { Group = "监控中心", Path = "/pages/work-order.html", Name = "客服工单" },
            new PermissionItem { Group = "监控中心", Path = "/pages/device-log.html", Name = "设备日志" },
            new PermissionItem { Group = "停车场管理", Path = "/pages/plate-record.html", Name = "车牌识别记录" },
            new PermissionItem { Group = "停车场管理", Path = "/pages/parking-monthly.html", Name = "月保车辆" },
            new PermissionItem { Group = "停车场管理", Path = "/pages/parking-temp.html", Name = "临保车辆" },
            new PermissionItem { Group = "停车场管理", Path = "/pages/parking-access.html", Name = "进出记录" },
            new PermissionItem { Group = "人脸管理", Path = "/pages/face-library.html", Name = "人脸库" },
            new PermissionItem { Group = "人脸管理", Path = "/pages/face-record.html", Name = "人脸识别记录" },
            new PermissionItem { Group = "系统管理", Path = "/pages/platform.html", Name = "平台配置" },
            new PermissionItem { Group = "系统管理", Path = "/pages/cascade.html", Name = "设备级联" },
            new PermissionItem { Group = "系统管理", Path = "/pages/media.html", Name = "流媒体服务器" },
            new PermissionItem { Group = "系统管理", Path = "/pages/model-manage.html", Name = "模型管理" },
            new PermissionItem { Group = "系统管理", Path = "/pages/user-manage.html", Name = "用户管理" },
            new PermissionItem { Group = "系统管理", Path = "/pages/role-manage.html", Name = "角色管理" },
            new PermissionItem { Group = "系统管理", Path = "/pages/sys-logs.html", Name = "操作日志" }
        };

        private static readonly object SeedLock = new object();
        private static bool _seeded;
        private const string TimeFmt = "yyyy-MM-dd HH:mm:ss";

        /* ============================ 初始化 ============================ */

        /// <summary>建内置角色 + 超管账号（幂等，进程内只跑一次）</summary>
        public static void EnsureSeed()
        {
            if (_seeded) { return; }
            lock (SeedLock)
            {
                if (_seeded) { return; }
                GbDatabase.Ensure();

                string now = DateTime.Now.ToString(TimeFmt);
                SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
                {
                    InsertRoleIfMissing(conn, AdminRoleCode, "超级管理员", "拥有全部菜单与账号管理权限", "*", true, now);
                    InsertRoleIfMissing(conn, "operator", "运维人员",
                        "设备监控与日志查看", "/pages/device.html,/pages/device-map.html,/pages/live-wall.html,/pages/video-square.html,/pages/device-log.html,/pages/play-record.html",
                        true, now);
                    InsertRoleIfMissing(conn, "viewer", "只读用户", "仅查看设备日志",
                        "/pages/device-log.html", true, now);

                    // 已存在的库不会重建内置角色：把新增的「播放记录」菜单幂等补给运维人员
                    using (SqliteCommand migrate = conn.CreateCommand())
                    {
                        migrate.CommandText = @"UPDATE gb_role SET permissions = permissions || ',/pages/play-record.html', updated_at = $t
WHERE code = 'operator' AND permissions NOT LIKE '%/pages/play-record.html%';";
                        migrate.Parameters.AddWithValue("$t", now);
                        migrate.ExecuteNonQuery();
                    }

                    using (SqliteCommand check = conn.CreateCommand())
                    {
                        check.CommandText = "SELECT COUNT(*) FROM gb_user WHERE username = $u;";
                        check.Parameters.AddWithValue("$u", DefaultAdminUser);
                        long exists = Convert.ToInt64(check.ExecuteScalar());
                        if (exists == 0)
                        {
                            using (SqliteCommand cmd = conn.CreateCommand())
                            {
                                cmd.CommandText = @"INSERT INTO gb_user(username, password_hash, display_name, role_code, enabled, created_at, updated_at)
VALUES($u, $p, $d, $r, 1, $t, $t);";
                                cmd.Parameters.AddWithValue("$u", DefaultAdminUser);
                                cmd.Parameters.AddWithValue("$p", PasswordHasher.Hash(DefaultAdminPassword));
                                cmd.Parameters.AddWithValue("$d", "超级管理员");
                                cmd.Parameters.AddWithValue("$r", AdminRoleCode);
                                cmd.Parameters.AddWithValue("$t", now);
                                cmd.ExecuteNonQuery();
                            }
                        }
                    }
                });

                _seeded = true;
            }
        }

        private static void InsertRoleIfMissing(SqliteConnection conn, string code, string name, string description,
            string permissions, bool builtin, string now)
        {
            using (SqliteCommand check = conn.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM gb_role WHERE code = $c;";
                check.Parameters.AddWithValue("$c", code);
                long exists = Convert.ToInt64(check.ExecuteScalar());
                if (exists > 0) { return; }
            }

            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO gb_role(code, name, description, permissions, builtin, enabled, created_at, updated_at)
VALUES($c, $n, $d, $p, $b, 1, $t, $t);";
                cmd.Parameters.AddWithValue("$c", code);
                cmd.Parameters.AddWithValue("$n", name);
                cmd.Parameters.AddWithValue("$d", description ?? "");
                cmd.Parameters.AddWithValue("$p", permissions ?? "");
                cmd.Parameters.AddWithValue("$b", builtin ? 1 : 0);
                cmd.Parameters.AddWithValue("$t", now);
                cmd.ExecuteNonQuery();
            }
        }

        /* ============================ 用户 ============================ */

        /// <summary>校验账号密码；成功返回用户（含角色），失败返回 null 并给出原因</summary>
        public static UserRecord Verify(string username, string password, out string message)
        {
            EnsureSeed();
            message = "";
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            {
                message = "请输入用户名和密码";
                return null;
            }

            UserRecord user = FindByUsername(username.Trim());
            if (user == null || !PasswordHasher.Verify(password, user.PasswordHash ?? ""))
            {
                message = "用户名或密码错误";
                return null;
            }
            if (!user.Enabled)
            {
                message = "该账号已被停用";
                return null;
            }
            if (string.IsNullOrEmpty(user.RoleCode))
            {
                message = "该账号未分配角色";
                return null;
            }

            RoleRecord role = GetRole(user.RoleCode);
            if (role == null || !role.Enabled)
            {
                message = "账号所属角色不存在或已停用";
                return null;
            }
            user.RoleName = role.Name;
            return user;
        }

        public static UserRecord FindByUsername(string username)
        {
            EnsureSeed();
            return QueryUser("WHERE u.username = $u", new SqliteParameter("$u", username));
        }

        /// <summary>大小写不敏感地查用户名（防止 "Admin" / "admin" 并存造成不可管理的变体账号）</summary>
        private static UserRecord FindByUsernameCaseInsensitive(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) { return null; }
            EnsureSeed();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM gb_user WHERE username = $u COLLATE NOCASE LIMIT 1;";
                cmd.Parameters.AddWithValue("$u", username.Trim());
                object value = cmd.ExecuteScalar();
                return value == null || value == DBNull.Value ? null : GetUser(Convert.ToInt64(value));
            }
        }

        public static UserRecord GetUser(long id)
        {
            EnsureSeed();
            return QueryUser("WHERE u.id = $id", new SqliteParameter("$id", id));
        }

        private static UserRecord QueryUser(string where, SqliteParameter parameter)
        {
            const string sql = @"SELECT u.id, u.username, u.password_hash, u.display_name, u.role_code,
       COALESCE(r.name, ''), u.enabled, u.created_at, u.updated_at, COALESCE(u.last_login_at, '')
FROM gb_user u LEFT JOIN gb_role r ON r.code = u.role_code ";

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql + where + " LIMIT 1;";
                if (parameter != null) { cmd.Parameters.Add(parameter); }
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? ReadUser(reader) : null;
                }
            }
        }

        public static List<UserRecord> LoadUsers(string keyword)
        {
            EnsureSeed();
            var list = new List<UserRecord>();
            var where = new StringBuilder();
            var parameters = new List<SqliteParameter>();
            string kw = (keyword ?? "").Trim();
            if (kw.Length > 0)
            {
                where.Append(" WHERE (u.username LIKE $kw OR COALESCE(u.display_name,'') LIKE $kw)");
                parameters.Add(new SqliteParameter("$kw", "%" + kw + "%"));
            }

            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT u.id, u.username, u.password_hash, u.display_name, u.role_code,
       COALESCE(r.name, ''), u.enabled, u.created_at, u.updated_at, COALESCE(u.last_login_at, '')
FROM gb_user u LEFT JOIN gb_role r ON r.code = u.role_code" + where + " ORDER BY u.id;";
                cmd.Parameters.AddRange(parameters.ToArray());
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { list.Add(ReadUser(reader)); }
                }
            }
            return list;
        }

        private static UserRecord ReadUser(SqliteDataReader reader)
        {
            return new UserRecord
            {
                Id = reader.GetInt64(0),
                Username = reader.IsDBNull(1) ? "" : reader.GetString(1),
                PasswordHash = reader.IsDBNull(2) ? "" : reader.GetString(2),
                DisplayName = reader.IsDBNull(3) ? "" : reader.GetString(3),
                RoleCode = reader.IsDBNull(4) ? "" : reader.GetString(4),
                RoleName = reader.IsDBNull(5) ? "" : reader.GetString(5),
                Enabled = !reader.IsDBNull(6) && reader.GetInt32(6) == 1,
                CreatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7),
                UpdatedAt = reader.IsDBNull(8) ? "" : reader.GetString(8),
                LastLoginAt = reader.IsDBNull(9) ? "" : reader.GetString(9)
            };
        }

        /// <summary>新增用户；用户名重复时抛异常</summary>
        public static long CreateUser(string username, string password, string displayName, string roleCode, bool enabled)
        {
            EnsureSeed();
            username = (username ?? "").Trim();
            if (username.Length == 0) { throw new ArgumentException("用户名不能为空"); }
            if (string.IsNullOrEmpty(password) || password.Length < 6) { throw new ArgumentException("密码至少 6 位"); }
            if (GetRole(roleCode) == null) { throw new ArgumentException("所选角色不存在"); }
            if (FindByUsernameCaseInsensitive(username) != null) { throw new ArgumentException("用户名已存在"); }

            long id = 0;
            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_user(username, password_hash, display_name, role_code, enabled, created_at, updated_at)
VALUES($u, $p, $d, $r, $e, $t, $t);
SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("$u", username);
                    cmd.Parameters.AddWithValue("$p", PasswordHasher.Hash(password));
                    cmd.Parameters.AddWithValue("$d", displayName ?? "");
                    cmd.Parameters.AddWithValue("$r", roleCode ?? "");
                    cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$t", now);
                    id = Convert.ToInt64(cmd.ExecuteScalar());
                }
            });
            return id;
        }

        /// <summary>修改用户；password 为空表示不改密码</summary>
        public static void UpdateUser(long id, string displayName, string roleCode, bool enabled, string password)
        {
            EnsureSeed();
            UserRecord user = GetUser(id);
            if (user == null) { throw new ArgumentException("用户不存在"); }
            if (GetRole(roleCode) == null) { throw new ArgumentException("所选角色不存在"); }
            if (string.Equals(user.Username, DefaultAdminUser, StringComparison.OrdinalIgnoreCase)
                && (!enabled || !string.Equals(roleCode, AdminRoleCode, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("内置超级管理员不允许停用或改角色");
            }
            if (!string.IsNullOrEmpty(password) && password.Length < 6)
            {
                throw new ArgumentException("密码至少 6 位");
            }

            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE gb_user SET display_name = $d, role_code = $r, enabled = $e, updated_at = $t
WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$d", displayName ?? "");
                    cmd.Parameters.AddWithValue("$r", roleCode ?? "");
                    cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$t", now);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                if (!string.IsNullOrEmpty(password))
                {
                    using (SqliteCommand cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "UPDATE gb_user SET password_hash = $p WHERE id = $id;";
                        cmd.Parameters.AddWithValue("$p", PasswordHasher.Hash(password));
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.ExecuteNonQuery();
                    }
                }
            });

            // 改动密码或停用后，旧会话立即失效
            if (!string.IsNullOrEmpty(password) || !enabled) { DeleteSessionsOfUser(id); }
        }

        public static void DeleteUser(long id)
        {
            EnsureSeed();
            UserRecord user = GetUser(id);
            if (user == null) { return; }
            if (string.Equals(user.Username, DefaultAdminUser, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("内置超级管理员不允许删除");
            }

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_user WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_user_session WHERE user_id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        public static void ChangePassword(long userId, string newPassword)
        {
            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 6)
            {
                throw new ArgumentException("密码至少 6 位");
            }
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE gb_user SET password_hash = $p, updated_at = $t WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$p", PasswordHasher.Hash(newPassword));
                    cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString(TimeFmt));
                    cmd.Parameters.AddWithValue("$id", userId);
                    cmd.ExecuteNonQuery();
                }
            });
            DeleteSessionsOfUser(userId);
        }

        public static void TouchLogin(long userId)
        {
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE gb_user SET last_login_at = $t WHERE id = $id;";
                    cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString(TimeFmt));
                    cmd.Parameters.AddWithValue("$id", userId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /* ============================ 角色 ============================ */

        public static List<RoleRecord> LoadRoles()
        {
            EnsureSeed();
            var list = new List<RoleRecord>();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT code, name, COALESCE(description, ''), COALESCE(permissions, ''),
       builtin, enabled, created_at, updated_at
FROM gb_role ORDER BY builtin DESC, code;";
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new RoleRecord
                        {
                            Code = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Description = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            Permissions = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            Builtin = !reader.IsDBNull(4) && reader.GetInt32(4) == 1,
                            Enabled = !reader.IsDBNull(5) && reader.GetInt32(5) == 1,
                            CreatedAt = reader.IsDBNull(6) ? "" : reader.GetString(6),
                            UpdatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7)
                        });
                    }
                }
            }
            return list;
        }

        public static RoleRecord GetRole(string code)
        {
            if (string.IsNullOrEmpty(code)) { return null; }
            EnsureSeed();
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT code, name, COALESCE(description, ''), COALESCE(permissions, ''),
       builtin, enabled, created_at, updated_at
FROM gb_role WHERE code = $c;";
                cmd.Parameters.AddWithValue("$c", code);
                using (SqliteDataReader reader = cmd.ExecuteReader())
                {
                    if (!reader.Read()) { return null; }
                    return new RoleRecord
                    {
                        Code = reader.IsDBNull(0) ? "" : reader.GetString(0),
                        Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                        Description = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        Permissions = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        Builtin = !reader.IsDBNull(4) && reader.GetInt32(4) == 1,
                        Enabled = !reader.IsDBNull(5) && reader.GetInt32(5) == 1,
                        CreatedAt = reader.IsDBNull(6) ? "" : reader.GetString(6),
                        UpdatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7)
                    };
                }
            }
        }

        public static void CreateRole(string code, string name, string description, string permissions, bool enabled)
        {
            EnsureSeed();
            code = (code ?? "").Trim();
            if (code.Length == 0) { throw new ArgumentException("角色编码不能为空"); }
            if (string.IsNullOrWhiteSpace(name)) { throw new ArgumentException("角色名称不能为空"); }
            if (GetRole(code) != null) { throw new ArgumentException("角色编码已存在"); }

            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_role(code, name, description, permissions, builtin, enabled, created_at, updated_at)
VALUES($c, $n, $d, $p, 0, $e, $t, $t);";
                    cmd.Parameters.AddWithValue("$c", code);
                    cmd.Parameters.AddWithValue("$n", name.Trim());
                    cmd.Parameters.AddWithValue("$d", description ?? "");
                    cmd.Parameters.AddWithValue("$p", permissions ?? "");
                    cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$t", now);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        public static void UpdateRole(string code, string name, string description, string permissions, bool enabled)
        {
            EnsureSeed();
            RoleRecord role = GetRole(code);
            if (role == null) { throw new ArgumentException("角色不存在"); }
            if (role.Builtin && role.Code == AdminRoleCode && !enabled)
            {
                throw new ArgumentException("内置超级管理员角色不允许停用");
            }
            if (role.Builtin && role.Code == AdminRoleCode)
            {
                permissions = "*"; // 超管权限不可裁剪，避免把自己锁在外面
            }

            string now = DateTime.Now.ToString(TimeFmt);
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE gb_role SET name = $n, description = $d, permissions = $p,
       enabled = $e, updated_at = $t WHERE code = $c;";
                    cmd.Parameters.AddWithValue("$n", string.IsNullOrWhiteSpace(name) ? role.Name : name.Trim());
                    cmd.Parameters.AddWithValue("$d", description ?? "");
                    cmd.Parameters.AddWithValue("$p", permissions ?? "");
                    cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$t", now);
                    cmd.Parameters.AddWithValue("$c", code);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        public static void DeleteRole(string code)
        {
            EnsureSeed();
            RoleRecord role = GetRole(code);
            if (role == null) { return; }
            if (role.Builtin) { throw new ArgumentException("内置角色不允许删除"); }

            int used;
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM gb_user WHERE role_code = $c;";
                cmd.Parameters.AddWithValue("$c", code);
                used = Convert.ToInt32(cmd.ExecuteScalar());
            }
            if (used > 0) { throw new ArgumentException("该角色下仍有 " + used + " 个用户，不能删除"); }

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_role WHERE code = $c;";
                    cmd.Parameters.AddWithValue("$c", code);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /* ============================ 会话 ============================ */

        public static string CreateSession(long userId, string ip, string userAgent)
        {
            EnsureSeed();
            string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .Replace("+", "-").Replace("/", "_").TrimEnd('=');
            string now = DateTime.Now.ToString(TimeFmt);
            string expires = DateTime.Now.AddHours(SessionHours).ToString(TimeFmt);

            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO gb_user_session(token, user_id, created_at, expires_at, ip, user_agent)
VALUES($tk, $u, $c, $e, $ip, $ua);
DELETE FROM gb_user_session WHERE expires_at < $c;";
                    cmd.Parameters.AddWithValue("$tk", token);
                    cmd.Parameters.AddWithValue("$u", userId);
                    cmd.Parameters.AddWithValue("$c", now);
                    cmd.Parameters.AddWithValue("$e", expires);
                    cmd.Parameters.AddWithValue("$ip", Limit(ip, 64));
                    cmd.Parameters.AddWithValue("$ua", Limit(userAgent, 300));
                    cmd.ExecuteNonQuery();
                }
            });
            return token;
        }

        /// <summary>按 Cookie token 取当前用户；token 无效/过期/账号停用返回 null</summary>
        public static UserRecord GetSessionUser(string token)
        {
            if (string.IsNullOrEmpty(token)) { return null; }
            EnsureSeed();

            long userId;
            using (SqliteConnection conn = GbDatabase.Open())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT user_id FROM gb_user_session
WHERE token = $tk AND expires_at > $now;";
                cmd.Parameters.AddWithValue("$tk", token);
                cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString(TimeFmt));
                object value = cmd.ExecuteScalar();
                if (value == null || value == DBNull.Value) { return null; }
                userId = Convert.ToInt64(value);
            }

            UserRecord user = GetUser(userId);
            if (user == null || !user.Enabled) { return null; }
            RoleRecord role = GetRole(user.RoleCode);
            if (role == null || !role.Enabled) { return null; }
            user.RoleName = role.Name;
            return user;
        }

        public static void DeleteSession(string token)
        {
            if (string.IsNullOrEmpty(token)) { return; }
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_user_session WHERE token = $tk;";
                    cmd.Parameters.AddWithValue("$tk", token);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        public static void DeleteSessionsOfUser(long userId)
        {
            SqliteWriteQueue.Run(GbDatabase.ConnStr, conn =>
            {
                using (SqliteCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM gb_user_session WHERE user_id = $u;";
                    cmd.Parameters.AddWithValue("$u", userId);
                    cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>权限判定："*" 或明确包含该菜单路径</summary>
        public static bool HasPermission(RoleRecord role, string path)
        {
            if (role == null || !role.Enabled) { return false; }
            string perms = role.Permissions ?? "";
            if (perms.Trim() == "*") { return true; }
            foreach (string item in perms.Split(','))
            {
                if (string.Equals(item.Trim(), path, StringComparison.OrdinalIgnoreCase)) { return true; }
            }
            return false;
        }

        public static bool IsAdmin(UserRecord user)
        {
            return user != null && string.Equals(user.RoleCode, AdminRoleCode, StringComparison.OrdinalIgnoreCase);
        }

        private static string Limit(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) { return ""; }
            return value.Length > max ? value.Substring(0, max) : value;
        }
    }

    /// <summary>PBKDF2-SHA256 密码哈希（格式：迭代次数.盐.Base64 哈希）</summary>
    public static class PasswordHasher
    {
        private const int Iterations = 100000;
        private const int SaltSize = 16;
        private const int KeySize = 32;

        public static string Hash(string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password ?? ""), salt, Iterations, HashAlgorithmName.SHA256, KeySize);
            return Iterations + "." + Convert.ToBase64String(salt) + "." + Convert.ToBase64String(key);
        }

        public static bool Verify(string password, string stored)
        {
            if (string.IsNullOrEmpty(stored)) { return false; }
            string[] parts = stored.Split('.');
            if (parts.Length != 3) { return false; }
            int iterations;
            if (!int.TryParse(parts[0], out iterations) || iterations <= 0) { return false; }
            try
            {
                byte[] salt = Convert.FromBase64String(parts[1]);
                byte[] expected = Convert.FromBase64String(parts[2]);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password ?? ""), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }
    }
}
