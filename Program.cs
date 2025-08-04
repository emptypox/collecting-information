using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using TL;
using WTelegram;
using Channel = TL.Channel;


class Program
{
    private static int maxPostsToProcess = 2000; // Максимальное количество постов по умолчанию
    private static long startFromPostId = 0; // ID поста для старта (0 = с начала)

    static async Task Main(string[] args)
    {
        Console.Write("Введите имя канала: ");
        string channelName = Console.ReadLine();

        Console.Write("Максимальное количество постов (по умолчанию 2000): ");
        string maxInput = Console.ReadLine();
        if (!string.IsNullOrEmpty(maxInput)) maxPostsToProcess = int.Parse(maxInput);

        Console.Write("ID поста для старта (0 - с начала): ");
        string startInput = Console.ReadLine();
        if (!string.IsNullOrEmpty(startInput)) startFromPostId = long.Parse(startInput);

        using var client = new Client(Config);
        using var dbContext = new TelegramDbContext();
        await dbContext.Database.EnsureCreatedAsync();

        try
        {
            Console.WriteLine("Авторизация...");
            var user = await client.LoginUserIfNeeded();
            Console.WriteLine($"Авторизован как {user}");

            var chats = await client.Messages_GetAllChats();
            var channel = chats.chats.Values
                .OfType<Channel>()
                .FirstOrDefault(c =>
                    c.username?.Equals(channelName, StringComparison.OrdinalIgnoreCase) == true);

            if (channel == null)
            {
                Console.WriteLine($"Канал '{channelName}' не найден!");
                return;
            }

            // Сохраняем канал в БД
            var group = await dbContext.Groups.FindAsync(channel.ID);
            if (group == null)
            {
                group = new Group { GroupId = channel.ID, GroupName = channel.Title };
                dbContext.Groups.Add(group);
            }
            else
            {
                if (group.GroupName != channel.Title)
                {
                    group.GroupName = channel.Title;
                    dbContext.Groups.Update(group);
                }
            }
            await dbContext.SaveChangesAsync();

            // Проверяем позицию для канала
            var position = await dbContext.Positions.FindAsync(channel.ID);
            if (position == null)
            {
                position = new Position { GroupId = channel.ID };
                dbContext.Positions.Add(position);
            }

            // Пагинация для получения сообщений
            var allMessages = new List<MessageBase>();
            var allUsersDict = new Dictionary<long, User>();
            int offsetId = 0;
            const int chunkSize = 100;
            int totalMessages = 0;
            int maxMessages = maxPostsToProcess * 100; // Оценка сообщений

            // Используем стартовый пост если указан
            if (startFromPostId > 0) offsetId = (int)startFromPostId;
            else if (position.LastProcessedMessageId > 0) offsetId = (int)position.LastProcessedMessageId;

            while (totalMessages < maxMessages)
            {
                int currentLimit = Math.Min(chunkSize, maxMessages - totalMessages);
                Console.WriteLine($"Получение сообщений [{totalMessages}...{totalMessages + currentLimit}]");

                var chunk = await client.Messages_GetHistory(channel, offset_id: offsetId, limit: currentLimit);

                if (chunk == null || chunk.Messages.Length == 0) break;

                // Извлекаем пользователей из чанка
                var chunkUsers = ExtractUsersFromResponse(chunk);
                foreach (var userEntry in chunkUsers)
                    allUsersDict[userEntry.Key] = userEntry.Value;

                allMessages.AddRange(chunk.Messages);
                totalMessages += chunk.Messages.Length;

                // Определяем ID для следующего запроса
                offsetId = chunk.Messages[^1].ID;

                if (chunk.Messages.Length < currentLimit) break;
                await Task.Delay(200);
            }

            // Реверс для порядка от старых к новым
            allMessages.Reverse();

            if (allMessages.Count == 0)
            {
                Console.WriteLine("В канале нет новых сообщений!");
                return;
            }

            Console.WriteLine($"Получено {allMessages.Count} сообщений. Начало обработки...");

            // Группируем сообщения в посты
            var posts = GroupMessagesIntoPosts(allMessages.ToArray());

            // Ограничиваем количество обрабатываемых постов
            if (posts.Count > maxPostsToProcess)
            {
                posts = posts.Take(maxPostsToProcess).ToList();
                Console.WriteLine($"Ограничение: будет обработано {maxPostsToProcess} постов");
            }

            // Обработка всех постов
            foreach (var post in posts)
            {
                await ProcessPost(client, post, dbContext, group.GroupId, channel, allUsersDict);
            }

            // Обновляем позицию
            var processedMessages = posts.SelectMany(post => post).ToList();
            if (processedMessages.Count > 0)
            {
                position.LastProcessedMessageId = processedMessages.Min(msg => msg.ID);
                position.ProcessedCount += posts.Count;
                await dbContext.SaveChangesAsync();
                Console.WriteLine($"Позиция обновлена. Последний ID: {position.LastProcessedMessageId}");
            }

            Console.WriteLine("Обработка завершена. Программа завершает работу.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка: {ex.Message}");
        }
    }

    private static Dictionary<long, User> ExtractUsersFromResponse(Messages_MessagesBase response)
    {
        return response switch
        {
            Messages_ChannelMessages channelMsg => channelMsg.users,
            Messages_Messages messages => messages.users,
            _ => new Dictionary<long, User>()
        };
    }
    static List<List<MessageBase>> GroupMessagesIntoPosts(MessageBase[] messages)
    {
        var posts = new List<List<MessageBase>>();
        List<MessageBase> currentPost = null;
        DateTime? lastDate = null;

        // Сообщения уже в правильном порядке (от старых к новым)
        foreach (var msg in messages)
        {
            if (lastDate == null || (msg.Date - lastDate.Value).TotalSeconds > 5)
            {
                currentPost = new List<MessageBase>();
                posts.Add(currentPost);
            }

            currentPost.Add(msg);
            lastDate = msg.Date;
        }

        // Реверс постов (новые первыми)
        posts.Reverse();
        return posts;
    }



    static async Task ProcessPost(
     Client client,
     List<MessageBase> postMessages,
     TelegramDbContext dbContext,
     long groupId,
     Channel channel,
     Dictionary<long, User> usersDict) // Изменённый тип параметра
    {
        if (postMessages[0] is not TL.Message firstMessage)
        {
            Console.WriteLine("Неверный тип сообщения");
            return;
        }

        Bio authorBio = null;
        if (firstMessage.from_id is PeerUser peerUser)
        {
            // Используем переданный словарь пользователей
            User userFromCache = null;
            usersDict?.TryGetValue(peerUser.user_id, out userFromCache);
            authorBio = await GetOrCreateUser(client, peerUser.user_id, dbContext, userFromCache);
        }

        var postText = new StringBuilder();
        int photoCount = 0;
        int documentCount = 0;
        bool hasText = false;

        foreach (var messageBase in postMessages)
        {
            if (messageBase is TL.Message message)
            {
                if (!string.IsNullOrEmpty(message.message))
                {
                    postText.AppendLine(message.message);
                    hasText = true;
                }

                if (message.media != null)
                {
                    if (message.media is MessageMediaPhoto)
                    {
                        photoCount++;
                    }
                    else if (message.media is MessageMediaDocument)
                    {
                        documentCount++;
                    }
                }
            }
        }

        if (!hasText)
        {
            postText.AppendLine("[Пост содержит только медиа]");
        }

        if (photoCount > 0 || documentCount > 0)
        {
            postText.AppendLine();
            if (photoCount > 0) postText.AppendLine($"📷 Фото: {photoCount}");
            if (documentCount > 0) postText.AppendLine($"📄 Документы: {documentCount}");
        }

        var messageEntity = new TelegramMessage
        {
            TelegramMessageId = firstMessage.ID,
            Text = postText.ToString(),
            Timestamp = firstMessage.Date,
            UserId = authorBio?.UserId ?? 0,
            GroupId = groupId
        };

        dbContext.Messages.Add(messageEntity);
        await dbContext.SaveChangesAsync();

        Console.WriteLine($"Сохранено сообщение ID: {messageEntity.MessageId} (Telegram ID: {firstMessage.ID})");

        await ProcessComments(client, channel, firstMessage.ID, dbContext, messageEntity.MessageId);
    }

    static async Task ProcessComments(
    Client client,
    Channel channel,
    long telegramPostId,
    TelegramDbContext dbContext,
    int dbPostId)
    {
        try
        {
            Console.WriteLine($"Получение комментариев для поста Telegram ID: {telegramPostId}...");

            var allComments = new List<MessageBase>();
            var allUsersDict = new Dictionary<long, User>();
            int offsetId = 0;
            const int chunkSize = 100;
            int totalComments = 0;
            const int maxComments = 500; // Ограничение комментариев на пост

            while (totalComments < maxComments)
            {
                int currentLimit = Math.Min(chunkSize, maxComments - totalComments);
                Console.WriteLine($"Получение комментариев [{totalComments}...{totalComments + currentLimit}]");

                var chunk = await client.Messages_GetReplies(
                    peer: channel,
                    msg_id: (int)telegramPostId,
                    limit: currentLimit,
                    offset_id: offsetId
                );

                if (chunk?.Messages == null || chunk.Messages.Length == 0) break;

                // Извлекаем пользователей
                var chunkUsers = ExtractUsersFromResponse(chunk);
                foreach (var userEntry in chunkUsers)
                    allUsersDict[userEntry.Key] = userEntry.Value;

                // Фильтруем сам пост (если присутствует)
                var filtered = chunk.Messages.Where(m => m.ID != telegramPostId).ToArray();

                allComments.AddRange(filtered);
                totalComments += filtered.Length;

                if (filtered.Length == 0 || totalComments >= maxComments) break;

                offsetId = filtered[^1].ID; // ID последнего комментария

                if (chunk.Messages.Length < currentLimit) break;

                // Задержка для избежания флуда
                await Task.Delay(200);
            }

            if (allComments.Count == 0)
            {
                Console.WriteLine("Комментарии не найдены");
                return;
            }

            int savedCount = 0;
            foreach (var msgBase in allComments)
            {
                if (msgBase is not TL.Message msg) continue;
                if (msg.ID == telegramPostId) continue; // Дополнительная проверка

                Console.WriteLine($"Обработка комментария ID: {msg.ID}");

                long? userId = null;
                User userFromCache = null;

                if (msg.from_id is PeerUser peerUser)
                {
                    userId = peerUser.user_id;
                    allUsersDict?.TryGetValue(userId.Value, out userFromCache);
                }

                if (userId == null)
                {
                    Console.WriteLine("Комментарий без автора-пользователя пропущен");
                    continue;
                }

                try
                {
                    Bio author = await GetOrCreateUser(client, userId.Value, dbContext, userFromCache);

                    var comment = new Comment
                    {
                        TelegramCommentId = msg.ID,
                        Text = msg.message ?? "[без текста]",
                        Timestamp = msg.Date,
                        UserId = userId.Value,
                        PostId = dbPostId
                    };

                    dbContext.Comments.Add(comment);
                    savedCount++;
                    Console.WriteLine($"Добавлен комментарий от пользователя: {author.Username}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Ошибка при сохранении комментария: {ex.Message}");
                }
            }

            await dbContext.SaveChangesAsync();
            Console.WriteLine($"Сохранено {savedCount} комментариев для поста {dbPostId}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка при получении комментариев: {ex.Message}");
        }
    }

    static async Task<Bio> GetOrCreateUser(
        Client client,
        long userId,
        TelegramDbContext dbContext,
        User userFromCache = null) // Добавлен необязательный параметр
    {
        // Проверяем существующую запись
        var existingBio = await dbContext.Bios.FindAsync(userId);
        if (existingBio != null)
        {
            // Обновляем данные при наличии информации из кеша
            if (userFromCache != null)
            {
                if (string.IsNullOrEmpty(existingBio.Username))
                    existingBio.Username = userFromCache.username ?? "";
                if (string.IsNullOrEmpty(existingBio.FirstName))
                    existingBio.FirstName = userFromCache.first_name ?? "";
                if (string.IsNullOrEmpty(existingBio.LastName))
                    existingBio.LastName = userFromCache.last_name ?? "";

                await dbContext.SaveChangesAsync();
            }
            return existingBio;
        }

        // Создаем новую запись
        Bio bio;
        if (userFromCache != null)
        {
            // Используем данные из кеша
            bio = new Bio
            {
                UserId = userId,
                Username = userFromCache.username ?? "unknown",
                FirstName = userFromCache.first_name ?? "",
                LastName = userFromCache.last_name ?? ""
            };
            dbContext.Bios.Add(bio);
            await dbContext.SaveChangesAsync();
            return bio;
        }

        // Пытаемся получить информацию через API
        try
        {
            var users = await client.Users_GetUsers(new[] { new InputUser(userId, 0) });
            if (users.Length > 0 && users[0] is User user)
            {
                bio = new Bio
                {
                    UserId = userId,
                    Username = user.username ?? "unknown",
                    FirstName = user.first_name ?? "",
                    LastName = user.last_name ?? ""
                };
                dbContext.Bios.Add(bio);
                await dbContext.SaveChangesAsync();
                return bio;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка получения пользователя {userId}: {ex.Message}");
        }

        // Создаем запись с минимальными данными
        bio = new Bio
        {
            UserId = userId,
            Username = "unknown",
            FirstName = "Unknown",
            LastName = "User"
        };
        dbContext.Bios.Add(bio);
        await dbContext.SaveChangesAsync();
        return bio;
    }

    static string Config(string what)
    {
        switch (what)
        {
            case "api_id": return "29557209";
            case "api_hash": return "0baf5bf35809c38df114d2d714da1a6e";
            case "phone_number": return "+79059953128";
            case "verification_code":
                Console.Write("Введите код из Telegram: ");
                return Console.ReadLine();
            case "password":
                Console.Write("Введите пароль 2FA: ");
                return Console.ReadLine();
            case "session_pathname": return "session.dat";
            default: return null;
        }
    }
}