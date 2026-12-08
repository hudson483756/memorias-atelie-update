using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace MemoriasAtelie
{
    public static class SincronizadorLocal
    {
        private const string FormatoUtc = "yyyy-MM-dd HH:mm:ss";

        public static void SincronizarComAndroid()
        {
            try
            {
                string pastaDocumentos = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string pastaBanco = Path.Combine(pastaDocumentos, "MemoriasAtelie", "BancoDados");

                string caminhoBancoWindows = Path.Combine(pastaBanco, "memoriasWindows.db");
                string caminhoBancoAndroid = Path.Combine(pastaBanco, "memoriasAndroid.db");

                if (!File.Exists(caminhoBancoWindows) || !File.Exists(caminhoBancoAndroid))
                {
                    return;
                }

                SqliteConnection.ClearAllPools();

                using (var conexaoWin = new SqliteConnection($"Data Source={caminhoBancoWindows}"))
                using (var conexaoAnd = new SqliteConnection($"Data Source={caminhoBancoAndroid}"))
                {
                    conexaoWin.Open();
                    conexaoAnd.Open();

                    GarantirEstruturaUuid(conexaoWin);
                    GarantirEstruturaUuid(conexaoAnd);

                    // 1. Traz novidades do Android para o Windows
                    ExecutarMesclagem(conexaoAnd, conexaoWin);

                    // 2. Envia novidades do Windows para o Android
                    ExecutarMesclagem(conexaoWin, conexaoAnd);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Erro na sincronização bidirecional: {ex.Message}");
            }
        }

        private static void GarantirEstruturaUuid(SqliteConnection conexao)
        {
            string[] tabelas = { "Clientes", "Produtos", "Encomendas" };
            foreach (var tabela in tabelas)
            {
                if (!ColunaExiste(conexao, tabela, "Uuid"))
                {
                    using (var cmd = new SqliteCommand($"ALTER TABLE {tabela} ADD COLUMN Uuid TEXT;", conexao))
                    {
                        cmd.ExecuteNonQuery();
                    }
                }

                string selectSemUuid = $"SELECT Id FROM {tabela} WHERE Uuid IS NULL OR TRIM(Uuid) = '';";
                using (var cmdSel = new SqliteCommand(selectSemUuid, conexao))
                using (var reader = cmdSel.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        int id = reader.GetInt32(0);
                        using (var cmdUpd = new SqliteCommand($"UPDATE {tabela} SET Uuid = @Uuid WHERE Id = @Id;", conexao))
                        {
                            cmdUpd.Parameters.AddWithValue("@Uuid", Guid.NewGuid().ToString());
                            cmdUpd.Parameters.AddWithValue("@Id", id);
                            cmdUpd.ExecuteNonQuery();
                        }
                    }
                }

                using (var cmdIdx = new SqliteCommand($"CREATE UNIQUE INDEX IF NOT EXISTS IX_{tabela}_Uuid ON {tabela}(Uuid);", conexao))
                {
                    cmdIdx.ExecuteNonQuery();
                }
            }
        }

        private static bool ColunaExiste(SqliteConnection conexao, string tabela, string coluna)
        {
            using (var cmd = new SqliteCommand($"PRAGMA table_info({tabela});", conexao))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (reader.GetString(1).Equals(coluna, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static void ExecutarMesclagem(SqliteConnection fonte, SqliteConnection destino)
        {
            using (var transacao = destino.BeginTransaction())
            {
                try
                {
                    MesclarClientes(fonte, destino, transacao);
                    MesclarProdutos(fonte, destino, transacao);
                    MesclarEncomendas(fonte, destino, transacao);
                    transacao.Commit();
                }
                catch
                {
                    transacao.Rollback();
                    throw;
                }
            }
        }

        private static DateTime ConverterDataUtc(string dataStr)
        {
            if (string.IsNullOrWhiteSpace(dataStr))
            {
                return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
            }

            string texto = dataStr.Trim();

            if (DateTimeOffset.TryParse(
                texto,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dtoUtc))
            {
                return dtoUtc.UtcDateTime;
            }

            if (DateTime.TryParseExact(
                texto,
                new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-ddTHH:mm:ss.fff" },
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dtExact))
            {
                return DateTime.SpecifyKind(dtExact, DateTimeKind.Utc);
            }

            if (DateTime.TryParse(
                texto,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dt))
            {
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            }

            return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        }

        private static string FormatarUtc(DateTime dataUtc)
        {
            return DateTime.SpecifyKind(dataUtc, DateTimeKind.Utc).ToString(FormatoUtc, CultureInfo.InvariantCulture);
        }

        private static string ObterOuGerarUuid(SqliteDataReader reader, int ordinal, SqliteConnection conexao, SqliteTransaction transacao, string tabela, int id)
        {
            string uuid = reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal).Trim();
            if (!string.IsNullOrWhiteSpace(uuid))
            {
                return uuid;
            }

            uuid = Guid.NewGuid().ToString();
            using (var cmd = new SqliteCommand($"UPDATE {tabela} SET Uuid = @Uuid WHERE Id = @Id;", conexao, transacao))
            {
                cmd.Parameters.AddWithValue("@Uuid", uuid);
                cmd.Parameters.AddWithValue("@Id", id);
                cmd.ExecuteNonQuery();
            }
            return uuid;
        }

        private static Dictionary<int, string> MapearIdParaUuidClientes(SqliteConnection conexao, SqliteTransaction transacao)
        {
            var mapa = new Dictionary<int, string>();
            using (var cmd = new SqliteCommand("SELECT Id, Uuid FROM Clientes;", conexao, transacao))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    string uuid = ObterOuGerarUuid(reader, 1, conexao, transacao, "Clientes", id);
                    mapa[id] = uuid;
                }
            }
            return mapa;
        }

        private static Dictionary<string, int> MapearUuidParaIdClientes(SqliteConnection conexao, SqliteTransaction transacao)
        {
            var mapa = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = new SqliteCommand("SELECT Id, Uuid FROM Clientes;", conexao, transacao))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    string uuid = ObterOuGerarUuid(reader, 1, conexao, transacao, "Clientes", id);
                    mapa[uuid] = id;
                }
            }
            return mapa;
        }

        private static void MesclarClientes(SqliteConnection fonte, SqliteConnection destino, SqliteTransaction transacao)
        {
            string selectQuery = "SELECT Id, Uuid, Nome, Whatsapp, Medidas, UltimaAtualizacao, DispositivoOrigem FROM Clientes;";

            using (var cmdFonte = new SqliteCommand(selectQuery, fonte))
            using (var reader = cmdFonte.ExecuteReader())
            {
                while (reader.Read())
                {
                    int idFonte = reader.GetInt32(0);
                    string uuid = ObterOuGerarUuid(reader, 1, fonte, transacao, "Clientes", idFonte);
                    string nome = reader.GetString(2);
                    string whatsapp = reader.IsDBNull(3) ? "" : reader.GetString(3);
                    string medidas = reader.IsDBNull(4) ? "" : reader.GetString(4);
                    string dataFonteStr = reader.IsDBNull(5) ? "1970-01-01 00:00:00" : reader.GetString(5);
                    string dispositivoOrigem = reader.IsDBNull(6) ? "Desconhecido" : reader.GetString(6);

                    DateTime dataFonteUtc = ConverterDataUtc(dataFonteStr);
                    string dataFonteUtcFormatada = FormatarUtc(dataFonteUtc);

                    string checkQuery = "SELECT UltimaAtualizacao FROM Clientes WHERE Uuid = @Uuid;";
                    using (var cmdCheck = new SqliteCommand(checkQuery, destino, transacao))
                    {
                        cmdCheck.Parameters.AddWithValue("@Uuid", uuid);
                        var res = cmdCheck.ExecuteScalar();

                        if (res == null || res == DBNull.Value)
                        {
                            string insert = @"INSERT INTO Clientes (Uuid, Nome, Whatsapp, Medidas, UltimaAtualizacao, DispositivoOrigem)
                                             VALUES (@Uuid, @Nome, @Whatsapp, @Medidas, @UltimaAtualizacao, @DispositivoOrigem);";
                            using (var cmdIns = new SqliteCommand(insert, destino, transacao))
                            {
                                cmdIns.Parameters.AddWithValue("@Uuid", uuid);
                                cmdIns.Parameters.AddWithValue("@Nome", nome);
                                cmdIns.Parameters.AddWithValue("@Whatsapp", whatsapp);
                                cmdIns.Parameters.AddWithValue("@Medidas", medidas);
                                cmdIns.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                cmdIns.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                cmdIns.ExecuteNonQuery();
                            }
                        }
                        else
                        {
                            DateTime dataDestinoUtc = ConverterDataUtc(res.ToString());
                            if (dataFonteUtc > dataDestinoUtc)
                            {
                                string update = @"UPDATE Clientes
                                                 SET Nome = @Nome, Whatsapp = @Whatsapp, Medidas = @Medidas,
                                                     UltimaAtualizacao = @UltimaAtualizacao, DispositivoOrigem = @DispositivoOrigem
                                                 WHERE Uuid = @Uuid;";
                                using (var cmdUpd = new SqliteCommand(update, destino, transacao))
                                {
                                    cmdUpd.Parameters.AddWithValue("@Uuid", uuid);
                                    cmdUpd.Parameters.AddWithValue("@Nome", nome);
                                    cmdUpd.Parameters.AddWithValue("@Whatsapp", whatsapp);
                                    cmdUpd.Parameters.AddWithValue("@Medidas", medidas);
                                    cmdUpd.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                    cmdUpd.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                    cmdUpd.ExecuteNonQuery();
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void MesclarProdutos(SqliteConnection fonte, SqliteConnection destino, SqliteTransaction transacao)
        {
            string selectQuery = "SELECT Id, Uuid, Nome, UltimaAtualizacao, DispositivoOrigem FROM Produtos;";

            using (var cmdFonte = new SqliteCommand(selectQuery, fonte))
            using (var reader = cmdFonte.ExecuteReader())
            {
                while (reader.Read())
                {
                    int idFonte = reader.GetInt32(0);
                    string uuid = ObterOuGerarUuid(reader, 1, fonte, transacao, "Produtos", idFonte);
                    string nome = reader.GetString(2);
                    string dataFonteStr = reader.IsDBNull(3) ? "1970-01-01 00:00:00" : reader.GetString(3);
                    string dispositivoOrigem = reader.IsDBNull(4) ? "Desconhecido" : reader.GetString(4);

                    DateTime dataFonteUtc = ConverterDataUtc(dataFonteStr);
                    string dataFonteUtcFormatada = FormatarUtc(dataFonteUtc);

                    string checkQuery = "SELECT UltimaAtualizacao FROM Produtos WHERE Uuid = @Uuid;";
                    using (var cmdCheck = new SqliteCommand(checkQuery, destino, transacao))
                    {
                        cmdCheck.Parameters.AddWithValue("@Uuid", uuid);
                        var res = cmdCheck.ExecuteScalar();

                        if (res == null || res == DBNull.Value)
                        {
                            string insert = @"INSERT INTO Produtos (Uuid, Nome, UltimaAtualizacao, DispositivoOrigem)
                                             VALUES (@Uuid, @Nome, @UltimaAtualizacao, @DispositivoOrigem);";
                            using (var cmdIns = new SqliteCommand(insert, destino, transacao))
                            {
                                cmdIns.Parameters.AddWithValue("@Uuid", uuid);
                                cmdIns.Parameters.AddWithValue("@Nome", nome);
                                cmdIns.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                cmdIns.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                cmdIns.ExecuteNonQuery();
                            }
                        }
                        else
                        {
                            DateTime dataDestinoUtc = ConverterDataUtc(res.ToString());
                            if (dataFonteUtc > dataDestinoUtc)
                            {
                                string update = @"UPDATE Produtos
                                                 SET Nome = @Nome, UltimaAtualizacao = @UltimaAtualizacao, DispositivoOrigem = @DispositivoOrigem
                                                 WHERE Uuid = @Uuid;";
                                using (var cmdUpd = new SqliteCommand(update, destino, transacao))
                                {
                                    cmdUpd.Parameters.AddWithValue("@Uuid", uuid);
                                    cmdUpd.Parameters.AddWithValue("@Nome", nome);
                                    cmdUpd.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                    cmdUpd.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                    cmdUpd.ExecuteNonQuery();
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void MesclarEncomendas(SqliteConnection fonte, SqliteConnection destino, SqliteTransaction transacao)
        {
            var mapaFonteIdParaUuid = MapearIdParaUuidClientes(fonte, transacao);
            var mapaDestinoUuidParaId = MapearUuidParaIdClientes(destino, transacao);

            string selectQuery = @"SELECT Id, Uuid, ClienteId, Produto, Descricao, FotosCaminhos, Valor, ValorPago, Status, Data, UltimaAtualizacao, DispositivoOrigem
                                   FROM Encomendas;";

            using (var cmdFonte = new SqliteCommand(selectQuery, fonte))
            using (var reader = cmdFonte.ExecuteReader())
            {
                while (reader.Read())
                {
                    int idFonte = reader.GetInt32(0);
                    string uuid = ObterOuGerarUuid(reader, 1, fonte, transacao, "Encomendas", idFonte);
                    int clienteIdFonte = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    string produto = reader.IsDBNull(3) ? "" : reader.GetString(3);
                    string descricao = reader.IsDBNull(4) ? "" : reader.GetString(4);
                    string fotosCaminhos = reader.IsDBNull(5) ? "" : reader.GetString(5);
                    double valor = reader.IsDBNull(6) ? 0.0 : reader.GetDouble(6);
                    double valorPago = reader.IsDBNull(7) ? 0.0 : reader.GetDouble(7);
                    string status = reader.IsDBNull(8) ? "Pendente" : reader.GetString(8);
                    string data = reader.IsDBNull(9) ? "" : reader.GetString(9);
                    string dataFonteStr = reader.IsDBNull(10) ? "1970-01-01 00:00:00" : reader.GetString(10);
                    string dispositivoOrigem = reader.IsDBNull(11) ? "Desconhecido" : reader.GetString(11);

                    int clienteIdDestino = clienteIdFonte;
                    if (mapaFonteIdParaUuid.TryGetValue(clienteIdFonte, out string clienteUuid) &&
                        mapaDestinoUuidParaId.TryGetValue(clienteUuid, out int idMapeado))
                    {
                        clienteIdDestino = idMapeado;
                    }

                    DateTime dataFonteUtc = ConverterDataUtc(dataFonteStr);
                    string dataFonteUtcFormatada = FormatarUtc(dataFonteUtc);

                    string checkQuery = "SELECT UltimaAtualizacao FROM Encomendas WHERE Uuid = @Uuid;";
                    using (var cmdCheck = new SqliteCommand(checkQuery, destino, transacao))
                    {
                        cmdCheck.Parameters.AddWithValue("@Uuid", uuid);
                        var res = cmdCheck.ExecuteScalar();

                        if (res == null || res == DBNull.Value)
                        {
                            string insert = @"INSERT INTO Encomendas (Uuid, ClienteId, Produto, Descricao, FotosCaminhos, Valor, ValorPago, Status, Data, UltimaAtualizacao, DispositivoOrigem)
                                             VALUES (@Uuid, @ClienteId, @Produto, @Descricao, @FotosCaminhos, @Valor, @ValorPago, @Status, @Data, @UltimaAtualizacao, @DispositivoOrigem);";
                            using (var cmdIns = new SqliteCommand(insert, destino, transacao))
                            {
                                cmdIns.Parameters.AddWithValue("@Uuid", uuid);
                                cmdIns.Parameters.AddWithValue("@ClienteId", clienteIdDestino);
                                cmdIns.Parameters.AddWithValue("@Produto", produto);
                                cmdIns.Parameters.AddWithValue("@Descricao", descricao);
                                cmdIns.Parameters.AddWithValue("@FotosCaminhos", fotosCaminhos);
                                cmdIns.Parameters.AddWithValue("@Valor", valor);
                                cmdIns.Parameters.AddWithValue("@ValorPago", valorPago);
                                cmdIns.Parameters.AddWithValue("@Status", status);
                                cmdIns.Parameters.AddWithValue("@Data", data);
                                cmdIns.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                cmdIns.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                cmdIns.ExecuteNonQuery();
                            }
                        }
                        else
                        {
                            DateTime dataDestinoUtc = ConverterDataUtc(res.ToString());
                            if (dataFonteUtc > dataDestinoUtc)
                            {
                                string update = @"UPDATE Encomendas
                                                 SET ClienteId = @ClienteId, Produto = @Produto, Descricao = @Descricao,
                                                     FotosCaminhos = @FotosCaminhos, Valor = @Valor, ValorPago = @ValorPago,
                                                     Status = @Status, Data = @Data, UltimaAtualizacao = @UltimaAtualizacao,
                                                     DispositivoOrigem = @DispositivoOrigem
                                                 WHERE Uuid = @Uuid;";
                                using (var cmdUpd = new SqliteCommand(update, destino, transacao))
                                {
                                    cmdUpd.Parameters.AddWithValue("@Uuid", uuid);
                                    cmdUpd.Parameters.AddWithValue("@ClienteId", clienteIdDestino);
                                    cmdUpd.Parameters.AddWithValue("@Produto", produto);
                                    cmdUpd.Parameters.AddWithValue("@Descricao", descricao);
                                    cmdUpd.Parameters.AddWithValue("@FotosCaminhos", fotosCaminhos);
                                    cmdUpd.Parameters.AddWithValue("@Valor", valor);
                                    cmdUpd.Parameters.AddWithValue("@ValorPago", valorPago);
                                    cmdUpd.Parameters.AddWithValue("@Status", status);
                                    cmdUpd.Parameters.AddWithValue("@Data", data);
                                    cmdUpd.Parameters.AddWithValue("@UltimaAtualizacao", dataFonteUtcFormatada);
                                    cmdUpd.Parameters.AddWithValue("@DispositivoOrigem", dispositivoOrigem);
                                    cmdUpd.ExecuteNonQuery();
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}