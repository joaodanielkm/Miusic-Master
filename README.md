# MiusicMaster 🎧

Jam musical em tempo real: crie uma sala, convide por link ou código e montem a fila juntos com links do **YouTube**, **YouTube Music** e **Spotify**.

Feito em **C# / ASP.NET Core 10** com **SignalR** (tempo real) e front-end em HTML/CSS/JS puro.

## Rodando

```bash
dotnet run
```

Abra `http://localhost:5170` (porta definida em `Properties/launchSettings.json`).

## Como funciona

1. **Criar sala** → você vira o **host** e recebe um código de 6 letras.
2. **Convidar** → botão "Copiar link" (`/?room=CÓDIGO`) ou "Copiar código".
3. **Adicionar música** → cole um link no campo. Aceita:
   - `youtube.com/watch?v=…`, `youtu.be/…`, `youtube.com/shorts/…`
   - `music.youtube.com/watch?v=…`
   - `open.spotify.com/track|album|playlist|episode/…` e `spotify:track:…`
4. A primeira música começa a tocar; as demais entram na fila. Quando termina, avança sozinha.

### Permissões

| Permissão | O que libera |
|---|---|
| ➕ Adicionar | colocar músicas na fila |
| 🗑 Remover | tirar músicas dos outros e reordenar |
| ⏯ Controlar | tocar, pausar e avançar no tempo |
| ⏭ Pular | pular e escolher a próxima |
| 📃 Playlist | importar uma playlist inteira de uma vez (começa liberada; o host pode bloquear) |

- O **host** tem todas as permissões, sempre.
- No **Painel do host** você define as permissões padrão de quem entra.
- Na lista de participantes o host liga/desliga cada permissão por pessoa, pode **expulsar** e **transferir o host**.
- Qualquer um pode remover a própria música da fila.
- Se o host sai, o participante mais antigo vira host automaticamente.

### Busca por nome e importação de playlist (YouTube)

Com a chave da YouTube Data API configurada, o campo de adicionar aceita também o **nome da música**: aparece uma lista de resultados (só vídeos da categoria Música que permitem incorporação) com a duração, e cada um tem um botão ➕.

Colar um **link de playlist** do YouTube ou do YouTube Music (`...playlist?list=...`) importa a playlist inteira, respeitando os limites da fila. Se o link tiver música e playlist (`watch?v=...&list=...`), a jam pergunta se é para importar tudo ou só a música. Mixes automáticos (`list=RD...`) e playlists privadas não podem ser importados.

**Configurar a chave:** crie um projeto no Google Cloud, ative a *YouTube Data API v3*, gere uma chave de API e coloque no arquivo `.env` (na pasta do projeto, fora do Git):

```
YOUTUBE_API_KEY=sua-chave
```

A cota grátis é de 10.000 unidades por dia: cada busca nova gasta ~101 (dá umas 90 buscas por dia; buscas repetidas vêm do cache por 12 h) e cada 50 músicas de playlist gastam 1. O limite diário de buscas fica em `YouTube:BuscasPorDia` (padrão 90). Sem a chave, a jam funciona como antes, só com links.

### Volume individual

Abaixo do player, cada pessoa tem o próprio controle de volume e um botão de mudo. Eles mudam só o player daquela pessoa: não mexem no volume do PC nem no dos outros. O valor fica salvo no navegador. Funciona nas faixas do YouTube e do YouTube Music; nas do Spotify o controle fica desativado (veja as limitações).

### Proteções contra abuso

- **Por conexão** (vale em qualquer lugar): até ~4 ações por segundo, até 5 músicas seguidas (depois 1 a cada 5 s) e até 5 entradas em sala seguidas. Quem passa do limite recebe um aviso "Calma!"; quem insiste 60 vezes seguidas é desconectado.
- **Por sala**: até 50 participantes, 200 músicas na fila e 15 músicas na fila por pessoa (o host não tem esse limite). No servidor todo, até 100 salas.
- **Por IP** (seção `Seguranca` do `appsettings.json`): conexões abertas, requisições por minuto e consultas de código de sala por minuto (contra quem fica chutando códigos). No Docker Desktop todo mundo chega com o mesmo IP, por isso o `docker-compose.yml` usa valores mais folgados.
- Entradas validadas: links de até 500 caracteres, posição do player válida, nomes sem caracteres invisíveis, mensagens de até 8 KB e respostas do YouTube/Spotify com tamanho limitado.

### Sincronização

O player do host é a fonte da verdade: ele avisa o fim da faixa e envia a posição a cada 4 s. Os demais corrigem o próprio player se a diferença passar de ~2,5 s.

## Estrutura

```
Program.cs                 – configuração, SignalR, arquivos estáticos
Hubs/JamHub.cs             – métodos chamados pelo cliente e eventos enviados
Services/RoomManager.cs    – salas em memória + todas as regras de permissão
Services/MusicLinkParser.cs– reconhece links YouTube / YT Music / Spotify
Services/MetadataService.cs– título/thumbnail via oEmbed (sem chave de API)
Models/Models.cs           – Room, Participant, Track, Permissions, DTOs
wwwroot/                   – index.html, style.css, app.js (players e UI)
```

## Limitações conhecidas

- **Spotify** toca via embed oficial: sem login no Spotify no navegador, toca só a prévia de 30 s; logado (Premium), toca inteira. Não há API de volume no embed.
- **YouTube Music** não tem player incorporável; o link é tocado pelo player do YouTube (mesmo vídeo/áudio).
- Vídeos com incorporação bloqueada pelo dono são pulados automaticamente.
- **Abra a jam pelo nome do PC, não pelo IP.** O YouTube recusa músicas de gravadora (erro 150, comum no YouTube Music) quando a página é aberta por um IP como `http://192.168.1.204:8080`; pelo nome (`http://nome-do-pc:8080`) elas tocam. Defina o endereço em `UrlPreferida` (no `docker-compose.yml`, variável `URL_PREFERIDA`): quem abrir pelo IP é levado para ele, ou vê um aviso com o link quando o navegador não consegue confirmar o endereço.
- Navegadores exigem um clique para liberar áudio; o botão "Entrar na jam" cuida disso.
- Salas vivem em memória: reiniciar o servidor apaga tudo. Quedas de conexão fazem o cliente reentrar na sala com o mesmo nome (o host pode mudar nesse intervalo).
